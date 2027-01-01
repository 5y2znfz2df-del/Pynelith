using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Pynelith.Island.Configuration;
using Pynelith.Island.Services;
using Pynelith.Island.Services.Lyrics;
using Pynelith.Island.Services.Media;
using Pynelith.Island.Services.Plugins;
using Pynelith.Island.Services.Siri;
using Pynelith.Plugins;

namespace Pynelith.Island.Views
{
    /// <summary>
    /// 独立设置窗口（macOS 系统设置同款版式）：左侧分页侧边栏，右侧分组卡片行。
    /// 所有控件直接读写唯一配置实例：写属性 → 配置变更 → 岛窗口实时应用并推给渲染模块。
    /// </summary>
    public partial class SettingsWindow : Window
    {
        // 设计令牌统一来自 Themes/DesignTokens.xaml；未加载到资源时回退到深色基准字面值。
        private static Brush TextPrimary => ThemeBrush("TextPrimary", Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));
        private static Brush TextSecondary => ThemeBrush("TextSecondary", Color.FromArgb(0x9E, 0xEB, 0xEB, 0xF5));
        private static Brush CardBrush => ThemeBrush("CardBrush", Color.FromArgb(0xFF, 0x1E, 0x1E, 0x23));
        private static Brush DividerBrush => ThemeBrush("DividerBrush", Color.FromArgb(0xFF, 0x2A, 0x2A, 0x30));
        private static Brush FieldBrush => ThemeBrush("FieldBrush", Color.FromArgb(0xFF, 0x24, 0x24, 0x29));
        private static Brush AccentBrush => ThemeBrush("AccentBrush", Color.FromArgb(0xFF, 0x0A, 0x84, 0xFF));

        /// <summary>按令牌键取全局画刷；找不到时用调用方给的基准色兜底（深色主题）。</summary>
        private static Brush ThemeBrush(string key, Color fallback)
            => Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

        private readonly ConfigService _service;
        private readonly LyricsService _lyrics;
        private readonly MediaSessionService _media;
        private readonly NotificationHistoryStore _history;
        private readonly SiriConfig _siriConfig;
        private readonly SiriService? _siri;
        private readonly PluginManager _plugins;
        private readonly PluginCatalogService _pluginCatalog;
        private StackPanel? _pluginListHost;
        private StackPanel? _catalogHost;
        private TextBlock? _catalogStatus;
        private SiriSpeaker? _previewSpeaker;
        private readonly List<Action> _refreshers = new List<Action>();
        private readonly Dictionary<string, UIElement> _pages = new Dictionary<string, UIElement>();
        private readonly Dictionary<string, Button> _sideButtons = new Dictionary<string, Button>();
        private readonly Dictionary<string, string> _sideTitles = new Dictionary<string, string>();
        private string _currentPage = string.Empty;
        private bool _loading;
        private TextBlock? _emptyNotice;
        private string _searchQuery = string.Empty;

        // 底部玻璃导航条的选中气泡（位置 / 宽度两条弹簧，参数取参考动效 tabs：响应 0.34s、阻尼比 0.82）
        private readonly Dictionary<string, TextBlock> _tabIcons = new Dictionary<string, TextBlock>();
        private readonly Dictionary<string, TextBlock> _tabLabels = new Dictionary<string, TextBlock>();
        private readonly SpringChannel _tabX = new SpringChannel { Response = 0.34, Zeta = 0.82 };
        private readonly SpringChannel _tabW = new SpringChannel { Response = 0.34, Zeta = 0.82 };
        private bool _tabAnimating;
        private long _tabLastTicks;

        /// <summary>系统当前深浅色模式的显示文本。</summary>
        private string _systemThemeLabel
            => SystemThemeService.ReadSystemTheme() == SystemThemeMode.Light ? "浅色" : "深色";

        private IslandConfig Config => _service.Config;

        public SettingsWindow(
            ConfigService service,
            LyricsService lyrics,
            MediaSessionService media,
            NotificationHistoryStore history,
            SiriConfig siriConfig,
            PluginManager plugins,
            PluginCatalogService pluginCatalog,
            SiriService? siri = null)
        {
            _service = service;
            _lyrics = lyrics;
            _media = media;
            _history = history;
            _siriConfig = siriConfig;
            _plugins = plugins;
            _pluginCatalog = pluginCatalog;
            _siri = siri;

            InitializeComponent();

            // 插件拖入即装：从资源管理器拖 zip 包或插件文件夹到窗口任意位置
            AllowDrop = true;
            PreviewDragOver += OnPluginDragOver;
            Drop += OnPluginDrop;

            BuildSidebar();
            BuildPages();

            // 搜索空状态：过滤当前页后一行都不剩时显示。
            _emptyNotice = new TextBlock
            {
                Text = "没有找到匹配的设置项",
                Foreground = TextSecondary,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 80, 0, 0),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };

            _loading = true;
            foreach (Action refresh in _refreshers)
            {
                refresh();
            }

            _loading = false;

            SelectPage("general");

            StateChanged += OnWindowStateChanged;
            Loaded += (_, _) => MoveTabBubble(_currentPage, false);
            SizeChanged += (_, _) => MoveTabBubble(_currentPage, false);
            Closed += (_, _) =>
            {
                StopTabAnimation();
                _previewSpeaker?.Dispose();
            };
        }

        #region 窗口外壳（macOS 交通灯）

        private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

        private void OnMinimizeWindow(object sender, RoutedEventArgs e)
            => WindowState = WindowState.Minimized;

        private void OnZoomWindow(object sender, RoutedEventArgs e)
            => WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;

        /// <summary>标题栏拖动；双击空白处等同于绿色按钮（放大 / 还原）。</summary>
        private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left || IsButtonSource(e.OriginalSource as DependencyObject))
            {
                return;
            }

            if (e.ClickCount == 2)
            {
                OnZoomWindow(sender, e);
                return;
            }

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标在拖动开始前已释放：忽略即可。
            }
        }

        private static bool IsButtonSource(DependencyObject? source)
        {
            while (source != null)
            {
                if (source is ButtonBase)
                {
                    return true;
                }

                source = VisualTreeHelper.GetParent(source);
            }

            return false;
        }

        /// <summary>最大化时去掉圆角与描边，避免圆角在屏幕边缘留下缺口。</summary>
        private void OnWindowStateChanged(object? sender, EventArgs e)
        {
            bool maximized = WindowState == WindowState.Maximized;
            WindowFrame.CornerRadius = new CornerRadius(maximized ? 0 : 12);
            WindowFrame.BorderThickness = new Thickness(maximized ? 0 : 1);
            ZoomLight.ToolTip = maximized ? "还原" : "放大";
        }

        #endregion

        #region 侧边栏

        private sealed class PageEntry
        {
            public string Key = string.Empty;
            public string Title = string.Empty;
            public string Glyph = string.Empty;
            public Brush Icon = Brushes.Gray;
        }

        private void BuildSidebar()
        {
            var entries = new[]
            {
                NewEntry("general", "通用", "⚙", LinearGradient("#8E8E93", "#636366")),
                NewEntry("appearance", "外观", "◐", LinearGradient("#BF5AF2", "#8944AB")),
                NewEntry("display", "显示内容", "▤", LinearGradient("#30D158", "#248A3D")),
                NewEntry("size", "尺寸与位置", "⇲", LinearGradient("#64D2FF", "#0A84FF")),
                NewEntry("notify", "通知与提示", "◈", LinearGradient("#FF6961", "#FF3B30")),
                NewEntry("blob", "融球", "◍", LinearGradient("#FFD60A", "#FF9F0A")),
                NewEntry("music", "音乐", "♫", LinearGradient("#FF6482", "#FF2D55")),
                NewEntry("plugins", "插件", "◫", LinearGradient("#5E5CE6", "#3634A3")),
                NewEntry("siri", "Siri", "◉", LinearGradient("#FF9F0A", "#FF6B00")),
            };

            // 液态玻璃导航胶囊：9 个分页均分宽度，图标在上、文字在下（参考图三）
            TabRail.Width = 64 * entries.Length + 12;
            var grid = new UniformGrid { Rows = 1, Columns = entries.Length };

            foreach (var entry in entries)
            {
                var icon = new TextBlock
                {
                    Text = entry.Glyph,
                    FontSize = 16,
                    Foreground = TextPrimary,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 1),
                };

                var label = new TextBlock
                {
                    Text = entry.Title,
                    FontSize = 10.5,
                    Foreground = TextPrimary,
                    HorizontalAlignment = HorizontalAlignment.Center,
                };

                var stack = new StackPanel { Orientation = Orientation.Vertical };
                stack.Children.Add(icon);
                stack.Children.Add(label);

                var button = new Button
                {
                    Style = (Style)FindResource("GlassTabButton"),
                    Content = stack,
                    Tag = entry.Key,
                    ToolTip = entry.Title,
                };
                button.Click += OnSideClick;

                _sideButtons[entry.Key] = button;
                _tabIcons[entry.Key] = icon;
                _tabLabels[entry.Key] = label;
                _sideTitles[entry.Key] = entry.Title;
                grid.Children.Add(button);
            }

            TabStack.Children.Add(grid);
        }

        private static PageEntry NewEntry(string key, string title, string glyph, Brush icon)
            => new PageEntry { Key = key, Title = title, Glyph = glyph, Icon = icon };

        private static Brush LinearGradient(string from, string to)
            => new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString(from),
                (Color)ColorConverter.ConvertFromString(to),
                new Point(0, 0),
                new Point(1, 1));

        private void OnSideClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string key)
            {
                SelectPage(key);
            }
        }

        private void SelectPage(string key)
        {
            if (!_pages.ContainsKey(key) || _currentPage == key)
            {
                return;
            }

            _currentPage = key;

            foreach (var pair in _sideButtons)
            {
                bool active = pair.Key == key;
                Brush ink = active ? AccentBrush : TextPrimary;
                _tabIcons[pair.Key].Foreground = ink;
                _tabLabels[pair.Key].Foreground = ink;
            }

            PageHost.Children.Clear();
            PageHost.Children.Add(_pages[key]);
            if (_emptyNotice != null)
            {
                PageHost.Children.Add(_emptyNotice);
            }

            PageTitle.Text = _sideTitles[key];
            ApplySearchFilter();
            MoveTabBubble(key, true);
        }

        /// <summary>
        /// 把选中气泡移到某个分页按钮下方（参考动效：弹簧位置 + 弹簧宽度，移动越快气泡被拉得越长，
        /// 落位回弹收回；关闭系统动画或动画时长设 0 时直接落位）。
        /// </summary>
        private void MoveTabBubble(string key, bool animate)
        {
            if (!_sideButtons.TryGetValue(key, out Button? button) || !IsLoaded || TabRailHost.ActualWidth <= 0)
            {
                return;
            }

            button.UpdateLayout();
            if (button.ActualWidth <= 0)
            {
                return;
            }

            Point origin = button.TransformToAncestor(TabRailHost).Transform(new Point(0, 0));
            double left = origin.X;
            double width = button.ActualWidth;

            if (!animate || !SystemParameters.ClientAreaAnimation || Config.AnimationDurationMs <= 0)
            {
                StopTabAnimation();
                _tabX.SnapTo(left);
                _tabW.SnapTo(width);
                ApplyTabBubble(left, width);
                return;
            }

            if (_tabW.Value <= 0)
            {
                // 首次出现：直接落在目标上，不做从 0 展开的难看动画
                _tabX.Value = left;
                _tabW.Value = width;
            }

            _tabX.SetTarget(left);
            _tabW.SetTarget(width);
            EnsureTabAnimation();
        }

        private void EnsureTabAnimation()
        {
            if (_tabAnimating)
            {
                return;
            }

            _tabAnimating = true;
            _tabLastTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnTabFrame;
        }

        private void StopTabAnimation()
        {
            if (!_tabAnimating)
            {
                return;
            }

            _tabAnimating = false;
            CompositionTarget.Rendering -= OnTabFrame;
        }

        private void OnTabFrame(object? sender, EventArgs e)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - _tabLastTicks) / (double)Stopwatch.Frequency;
            if (dt < 1.0 / 120 - 0.0005)
            {
                return;
            }

            _tabLastTicks = now;
            bool settledX = _tabX.Advance(dt);
            bool settledW = _tabW.Advance(dt);

            // 拉伸：横向速度越大气泡越宽，落位后自然收回
            double stretch = Math.Min(Math.Abs(_tabX.Velocity) * 0.018, 14);
            ApplyTabBubble(_tabX.Value - stretch * 0.5, _tabW.Value + stretch);

            if (settledX && settledW)
            {
                _tabX.Value = _tabX.Target;
                _tabW.Value = _tabW.Target;
                ApplyTabBubble(_tabX.Target, _tabW.Target);
                StopTabAnimation();
            }
        }

        private void ApplyTabBubble(double left, double width)
        {
            TabBubble.Width = Math.Max(0, width);
            Canvas.SetLeft(TabBubble, Math.Max(0, left));
        }

        /// <summary>底部圆形搜索按钮：展开 / 收起标题栏里的搜索框。</summary>
        private void OnToggleSearch(object sender, RoutedEventArgs e)
        {
            if (SearchField.Visibility == Visibility.Visible)
            {
                SearchBox.Text = string.Empty;
                SearchField.Visibility = Visibility.Collapsed;
                return;
            }

            SearchField.Visibility = Visibility.Visible;
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        }

        /// <summary>搜索框按 Esc 收起并清空关键词。</summary>
        private void OnSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                SearchBox.Text = string.Empty;
                SearchField.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
        }

        #endregion

        #region 页面构建

        private void BuildPages()
        {
            _pages["general"] = BuildGeneralPage();
            _pages["appearance"] = BuildAppearancePage();
            _pages["display"] = BuildDisplayPage();
            _pages["size"] = BuildSizePage();
            _pages["notify"] = BuildNotifyPage();
            _pages["blob"] = BuildBlobPage();
            _pages["music"] = BuildMusicPage();
            _pages["plugins"] = BuildPluginsPage();
            _pages["siri"] = BuildSiriPage();
        }

        private UIElement BuildGeneralPage()
        {
            var page = NewPage();

            var island = NewGroup(page, "灵动岛");
            AddSegmented(island, "动画帧率",
                new[] { ("120", "120 fps"), ("60", "60 fps"), ("30", "30 fps"), ("0", "关闭") },
                () => Config.AnimationFps.ToString(),
                v => Config.AnimationFps = int.TryParse(v, out int fps) ? fps : 120,
                resetTo: "120");
            AddSegmented(island, "动画档位", AnimationQualityModes.All,
                () => Config.AnimationQuality,
                v => Config.AnimationQuality = v,
                resetTo: AnimationQualityModes.Auto);
            AddStepper(island, "动画时长 (ms)", 0, 800, 20, 0,
                () => Config.AnimationDurationMs, v => Config.AnimationDurationMs = (int)Math.Round(v));
            AddToggle(island, "悬停自动展开",
                () => Config.HoverExpand, v => Config.HoverExpand = v);
            AddToggle(island, "全屏应用时自动隐藏",
                () => Config.HideInFullscreen, v => Config.HideInFullscreen = v);
            AddNote(island, "档位说明",
                "极致质感 = 8ms 子步的完整多通道弹簧（默认）；平衡 = 16ms 子步，气泡 / 透镜等次要形变走缓动；"
                + "省电 = 关闭子步积分，全部改为指数缓动，玻璃采样降到 12fps，帧率上限仍是 60（低于 60 的展开动画会明显一顿一顿）。");
            AddNote(island, "自动降级",
                "选「自动」时按显卡显存决定起始档位，并在动画过程中检测实际帧耗时：连续慢帧自动降一档，"
                + "长时间余量充足才回弹。降级时岛上会亮一颗极小的橙点，不弹通知。");
            AddNote(island, "插件下限",
                "动画皮肤插件可通过 IAnimationQualityAware 声明自己需要的档位，自动降级不会低于该档位。");
            AddNote(island, "性能建议",
                "老笔记本把动画帧率降到 30 fps 或关闭，形变会直接落位，不再逐帧重绘弹簧与玻璃采样。");
            AddNote(island, "全屏降载",
                "检测到游戏 / 全屏视频在前台时，岛屿自动隐藏并停掉全部刷新定时器与抓屏采样，"
                + "退出全屏后自动恢复，避免抢 GPU 造成掉帧。");

            var hotkey = NewGroup(page, "显示 / 隐藏");
            AddToggle(hotkey, "启用全局快捷键",
                () => Config.VisibilityHotkeyEnabled, v => Config.VisibilityHotkeyEnabled = v);
            AddTextBox(hotkey, "快捷键",
                () => Config.VisibilityHotkey, v => Config.VisibilityHotkey = v);
            AddNote(hotkey, "格式", "修饰键 + 字母/数字/F1~F24，例如 Ctrl+Alt+H；修改后立即生效。");
            AddNote(hotkey, "产品定位", "桌面顶部的轻量状态胶囊：时间 + CPU/内存；有音乐时自动接管显示");

            var tools = NewGroup(page, "工具面板");
            AddToggle(tools, "剪贴板历史",
                () => Config.ShowClipboardHistory, v => Config.ShowClipboardHistory = v);
            AddToggle(tools, "代码计时器",
                () => Config.ShowCodeTimer, v => Config.ShowCodeTimer = v);
            AddStepper(tools, "历史保留条数", 1, 100, 1, 0,
                () => Config.ClipboardHistoryLimit, v => Config.ClipboardHistoryLimit = (int)Math.Round(v));
            AddDescription(tools,
                "在岛上右键「工具面板」打开：计时器复用 1 秒节拍，剪贴板监听由系统消息驱动、"
                + "不轮询；关闭剪贴板历史后连监听窗口都不会创建。");

            var config = NewGroup(page, "配置");
            AddNote(config, "配置文件", _service.ConfigPath);
            AddButton(config, "导出配置…", OnExportConfig);
            AddButton(config, "导入配置…", OnImportConfig);
            AddDescription(config,
                "导出把当前全部设置写成一份 JSON（与 config.json 同格式），可备份或带到另一台机器；"
                + "导入会用文件里的设置覆盖当前全部设置（先二次确认），成功后立即生效并落盘。");

            return page;
        }

        /// <summary>导出当前配置到用户选择的 JSON 文件。</summary>
        private void OnExportConfig()
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出 Pynelith 配置",
                Filter = "JSON 配置 (*.json)|*.json",
                FileName = "Pynelith-config.json",
                AddExtension = true,
                OverwritePrompt = true,
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                ConfigStore.Export(Config, dialog.FileName);
                MessageBox.Show(this, $"配置已导出到：\n{dialog.FileName}", "Pynelith",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"导出失败：{ex.Message}", "Pynelith",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>从用户选择的 JSON 文件导入配置；覆盖前二次确认，失败不覆盖。</summary>
        private void OnImportConfig()
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入 Pynelith 配置",
                Filter = "JSON 配置 (*.json)|*.json|所有文件 (*.*)|*.*",
                CheckFileExists = true,
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            IslandConfig? imported = ConfigStore.Import(dialog.FileName);
            if (imported == null)
            {
                MessageBox.Show(this, "这个文件不是有效的 Pynelith 配置文件，当前设置未改动。", "Pynelith",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var confirm = MessageBox.Show(this,
                "导入会覆盖当前全部设置（包括主题、尺寸、动画与玻璃参数），是否继续？", "Pynelith",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            _service.Replace(imported);
            RefreshAllControls();
            MessageBox.Show(this, "配置已导入并生效。", "Pynelith",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private UIElement BuildAppearancePage()
        {
            var page = NewPage();

            var theme = NewGroup(page, "主题");
            AddSegmented(theme, "界面主题", ThemeStyles.All,
                () => Config.Theme, v => Config.Theme = v,
                resetTo: ThemeStyles.LiquidGlass);
            AddNote(theme, "液态玻璃", "抓屏折射 + 色散，最接近真实玻璃；会占用少量 CPU");
            AddNote(theme, "纯黑 / 磨砂", "静态底色，不做屏幕采样，适合低配机器或省电场景");

            var follow = NewGroup(page, "跟随系统");
            AddToggle(follow, "深浅色跟随系统",
                () => Config.FollowSystemTheme, v => Config.FollowSystemTheme = v);
            AddNote(follow, "当前系统模式", _systemThemeLabel);
            AddDescription(follow,
                "开启后，系统切到浅色时纯黑 / 磨砂主题会自动换成浅色底，图标与文字同步反相；"
                + "液态玻璃本身是抓屏折射，不受此项影响。");

            var compat = NewGroup(page, "兼容");
            AddToggle(compat, "兼容模式（降低动画开销）",
                () => Config.ScreenshotCompatible, v => Config.ScreenshotCompatible = v);
            AddDescription(compat,
                "开启后放慢融球与呼吸动画，并让窗口可以被截图/录屏拍到："
                + "液态玻璃改为静态半透明玻璃片（不做抓屏折射），性能也更好；关闭后恢复真实折射，"
                + "此时窗口为保证采样不被自身污染会从截图/录屏中隐去。");

            var glass = NewGroup(page, "玻璃");
            AddSegmented(glass, "性能档位", GlassPerformanceModes.All,
                () => Config.Glass.PerformanceMode, v => Config.Glass.PerformanceMode = v,
                resetTo: GlassPerformanceModes.Auto);
            AddNote(glass, "档位说明",
                "高性能 = 实时抓屏 24fps + 完整折射/色散；均衡 = 16fps、轻量折射、关闭色散；"
                + "节能 = 不抓屏的静态玻璃片；关闭 = 普通半透明面板。自动按显存与动画档位落档。");
            AddSegmented(glass, "材质", GlassMaterials.All,
                () => Config.Glass.Material, v => Config.Glass.Material = v,
                resetTo: GlassMaterials.Regular);
            AddNote(glass, "材质说明",
                "常规 = 保留自适应着色，可读性最好；清透 = 几乎不染色、模糊更轻，主要靠折射与边缘高光成形。");
            AddStepper(glass, "染色程度", 0, 1, 0.01, 2,
                () => Config.Glass.Tint, v => Config.Glass.Tint = v, resetTo: 0);
            AddStepper(glass, "模糊半径", 0, 12, 0.5, 1,
                () => Config.Glass.BlurRadius, v => Config.Glass.BlurRadius = v, resetTo: 2);
            AddStepper(glass, "折射强度", 0, 2, 0.05, 2,
                () => Config.Glass.Refraction, v => Config.Glass.Refraction = v, resetTo: 1.1);
            AddStepper(glass, "色散强度", 0, 0.3, 0.01, 2,
                () => Config.Glass.Dispersion, v => Config.Glass.Dispersion = v, resetTo: 0.15);
            AddStepper(glass, "边缘厚度", 8, 80, 2, 0,
                () => Config.Glass.EdgeThickness, v => Config.Glass.EdgeThickness = v, resetTo: 44);
            AddStepper(glass, "Fresnel 高光", 0, 1, 0.05, 2,
                () => Config.Glass.Fresnel, v => Config.Glass.Fresnel = v, resetTo: 0);
            AddStepper(glass, "圆角半径", 0, 60, 1, 0,
                () => Config.CornerRadius, v => Config.CornerRadius = v, resetTo: 24);
            AddButton(glass, "恢复玻璃默认值", () =>
            {
                Config.Glass.ResetToDefaults();
                RefreshAllControls();
            });
            AddDescription(glass,
                "保持液态玻璃的折射、模糊与边缘光，只把玻璃压向黑色：染色 0 = 不染色，1 = 最大 85% 黑色；"
                + "兼容模式下同样生效。带 ↺ 标记的行表示当前值偏离默认值，点 ↺ 可单项恢复。"
                + "材质参数全部即时生效，只有性能档位在「抓屏 ↔ 静态玻璃片」之间切换时会重装玻璃层。");

            var layout = NewGroup(page, "排版");
            AddStepper(layout, "全局缩放", 0.4, 1.8, 0.05, 2,
                () => Config.GlobalScale, v => Config.GlobalScale = v, "×");

            return page;
        }

        private UIElement BuildDisplayPage()
        {
            var page = NewPage();

            var content = NewGroup(page, "空闲态内容");
            AddToggle(content, "显示时间",
                () => Config.ShowClock, v => Config.ShowClock = v);
            AddToggle(content, "显示待机文字",
                () => Config.ShowIdleHint, v => Config.ShowIdleHint = v);
            AddToggle(content, "显示 CPU / 内存占用",
                () => Config.ShowSystemMetrics, v => Config.ShowSystemMetrics = v);
            AddNote(content, "自适应宽度", "胶囊按实际内容自动收缩/展开，关闭全部选项后只保留提示点");

            var metrics = NewGroup(page, "资源监控");
            AddNote(metrics, "数据来源", "Win32 GetSystemTimes / GlobalMemoryStatusEx，每秒刷新一次");
            AddNote(metrics, "采样开销", "只做两次系统调用，不依赖性能计数器；关闭后完全停止采样");
            AddNote(metrics, "高负载提示", "CPU 或内存超过 85% 时数值转为橙红色");

            return page;
        }

        private UIElement BuildSizePage()
        {
            var page = NewPage();

            var collapsed = NewGroup(page, "空闲尺寸");
            AddStepper(collapsed, "宽度", 0, 1200, 2, 0,
                () => Config.CollapsedWidth, v => Config.CollapsedWidth = v);
            AddNote(collapsed, "自适应", "不设下限，可调到 0；常用 120~240");
            AddStepper(collapsed, "高度", 0, 400, 1, 0,
                () => Config.CollapsedHeight, v => Config.CollapsedHeight = v);

            var expanded = NewGroup(page, "媒体尺寸");
            AddStepper(expanded, "宽度", 0, 1200, 4, 0,
                () => Config.ExpandedWidth, v => Config.ExpandedWidth = v);
            AddNote(expanded, "高度", "始终与空闲态一致，避免遮挡视野");

            var offset = NewGroup(page, "屏幕偏移");
            AddStepper(offset, "水平偏移 X", -800, 800, 2, 0,
                () => Config.ScreenOffsetX, v => Config.ScreenOffsetX = v);
            AddStepper(offset, "垂直偏移 Y", -40, 300, 1, 0,
                () => Config.ScreenOffsetY, v => Config.ScreenOffsetY = v);

            // ---- 多显示器与逐屏 DPI ----
            var display = NewGroup(page, "显示器");
            AddDropdown(display, "停靠屏幕", BuildMonitorOptions(),
                () => Config.MonitorIndex.ToString(),
                v => Config.MonitorIndex = int.TryParse(v, out int index) ? index : -1);

            foreach (var monitor in MonitorService.GetMonitors())
            {
                AddNote(display, DescribeMonitor(monitor), DescribeMonitorDetail(monitor));
            }

            AddDescription(display,
                "多屏环境下可以指定岛停在哪一块屏上；混合缩放（如主屏 100% + 副屏 150%）时，"
                + "岛会按目标屏自己的 DPI 计算位置与抓屏采样，不会出现错位。");

            return page;
        }

        /// <summary>显示器下拉选项：自动 + 每一块屏。</summary>
        private static (string Key, string Name)[] BuildMonitorOptions()
        {
            var options = new List<(string, string)>
            {
                ("-1", "自动（跟随当前屏幕）"),
            };

            var monitors = MonitorService.GetMonitors();
            for (int i = 0; i < monitors.Count; i++)
            {
                var monitor = monitors[i];
                string label = $"屏幕 {i + 1}";
                if (monitor.IsPrimary)
                {
                    label += "（主屏）";
                }

                options.Add((i.ToString(), label));
            }

            return options.ToArray();
        }

        private static string DescribeMonitor(MonitorInfo monitor)
        {
            string label = monitor.IsPrimary ? "主屏" : "副屏";
            return $"{label} · 缩放 {Math.Round(monitor.DpiScale * 100)}%";
        }

        private static string DescribeMonitorDetail(MonitorInfo monitor)
        {
            var work = monitor.WorkArea;
            return $"{Math.Round(work.Width)} × {Math.Round(work.Height)} DIP";
        }

        private UIElement BuildNotifyPage()
        {
            var page = NewPage();

            var takeover = NewGroup(page, "接管");
            AddToggle(takeover, "接管全部系统通知",
                () => Config.TakeoverNotifications, v => Config.TakeoverNotifications = v);
            AddNote(takeover, "接管状态", SystemNotificationBridge.Status);
            AddNote(takeover, "说明", "接管只决定是否撤下系统原生通知；消息始终会在岛内展示");

            var link = new TextBlock
            {
                Text = "未授权？点此打开「系统设置 → 通知 → 通知访问」允许 Pynelith",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x0A, 0x84, 0xFF)),
                Cursor = Cursors.Hand,
                Margin = new Thickness(14, 2, 14, 10),
            };
            link.MouseLeftButtonUp += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo("ms-settings:notifications") { UseShellExecute = true });
                }
                catch (Exception)
                {
                    // 打不开设置页时忽略。
                }
            };
            takeover.Children.Add(link);

            var display = NewGroup(page, "消息展示");
            AddStepper(display, "消息停留 (ms)", 1500, 15000, 500, 0,
                () => Config.NotificationDurationMs, v => Config.NotificationDurationMs = (int)Math.Round(v));
            AddNote(display, "展示方式", "通知到达时岛自动展开并完整显示正文，停留后平滑收回");
            AddNote(display, "过滤规则", "无黑白名单：所有系统通知都会展示");
            AddNote(display, "授权", "若列表为空，请在上方打开「通知访问」允许 Pynelith 读取通知");

            // ---- 通知历史：按应用分组 ----
            var history = NewGroup(page, "通知历史");
            AddNote(history, "保存位置", NotificationHistoryStore.FilePath);
            AddNote(history, "保留策略", $"最近 {NotificationHistoryStore.MaxEntries} 条，{NotificationHistoryStore.MaxAge.Days} 天内有效");
            AddNote(history, "分组方式", "按应用分组，同一应用的多条通知收在一起");

            var historyHost = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            history.Children.Add(historyHost);

            var clearButton = new Button
            {
                Content = "清空历史",
                Cursor = Cursors.Hand,
                Foreground = TextPrimary,
                FontSize = 12,
                Padding = new Thickness(14, 5, 14, 5),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(14, 6, 14, 0),
            };
            clearButton.Click += (_, _) => _history.Clear();
            history.Children.Add(clearButton);

            void RefreshHistory()
            {
                historyHost.Children.Clear();

                var groups = _history.Groups;
                if (groups.Count == 0)
                {
                    historyHost.Children.Add(new TextBlock
                    {
                        Text = "暂无历史通知",
                        FontSize = 11.5,
                        Foreground = TextSecondary,
                        Margin = new Thickness(14, 6, 14, 6),
                    });
                    return;
                }

                foreach (var group in groups)
                {
                    historyHost.Children.Add(BuildHistoryGroup(group));
                }
            }

            RefreshHistory();
            _refreshers.Add(RefreshHistory);
            _history.Changed += (_, _) => Dispatcher.BeginInvoke(RefreshHistory);

            return page;
        }

        /// <summary>
        /// 融球（第二视觉层）设置页。
        /// 主岛负责持续系统信息，融球负责高优先级状态提醒；
        /// 所有触发来源、通知筛选与外观交互都收敛在这里。
        /// </summary>
        private UIElement BuildBlobPage()
        {
            var page = NewPage();

            var master = NewGroup(page, "融球状态提醒");
            AddToggle(master, "启用融球小球",
                () => Config.EnableBlobIndicator, v => Config.EnableBlobIndicator = v);
            AddDescription(master,
                "状态触发时从主岛边缘挤出一颗液态小球，经「拉伸 — 断开 — 回弹」独立悬浮；"
                + "状态结束或点击归位后自动融回主岛。");

            var sources = NewGroup(page, "触发来源");
            AddToggle(sources, "麦克风被占用",
                () => Config.BlobMicrophone, v => Config.BlobMicrophone = v);
            AddToggle(sources, "摄像头被占用",
                () => Config.BlobCamera, v => Config.BlobCamera = v);
            AddToggle(sources, "屏幕录制",
                () => Config.BlobScreenRecording, v => Config.BlobScreenRecording = v);
            AddToggle(sources, "性能告警",
                () => Config.BlobPerformance, v => Config.BlobPerformance = v);
            AddStepper(sources, "性能阈值 (%)", 50, 100, 5, 0,
                () => Config.BlobPerformanceThreshold, v => Config.BlobPerformanceThreshold = (int)Math.Round(v));
            AddToggle(sources, "高优先级通知",
                () => Config.BlobNotification, v => Config.BlobNotification = v);
            AddToggle(sources, "插件动作反馈",
                () => Config.BlobPlugin, v => Config.BlobPlugin = v);
            AddToggle(sources, "AI 助手状态",
                () => Config.BlobSiri, v => Config.BlobSiri = v);
            AddNote(sources, "麦克风 / 录屏检测（实验性）",
                "读取 Windows 隐私用量注册表判断是否有应用正在使用麦克风 / 录屏；"
                + "部分系统版本或第三方软件不会写入该记录，检测可能不生效，不影响其它功能。");
            AddNote(sources, "性能告警",
                "CPU 或内存持续 5 秒高于阈值才触发，触发后 60 秒内不重复提醒。");
            AddNote(sources, "通知规则",
                "通知默认不触发小球；填写应用白名单或关键词后，命中才弹出，避免打扰。");

            var filter = NewGroup(page, "通知筛选");
            AddTextBox(filter, "应用白名单",
                () => Config.BlobNotificationApps, v => Config.BlobNotificationApps = v);
            AddTextBox(filter, "关键词",
                () => Config.BlobNotificationKeywords, v => Config.BlobNotificationKeywords = v);
            AddNote(filter, "格式",
                "多个值用逗号分隔；应用名命中白名单，或通知标题 / 正文命中任一关键词时触发。");

            var look = NewGroup(page, "外观与交互");
            AddStepper(look, "小球直径 (%)", 50, 100, 5, 0,
                () => Config.BlobDiameterRatio * 100, v => Config.BlobDiameterRatio = v / 100);
            AddToggle(look, "悬停显示预览",
                () => Config.BlobHoverPreview, v => Config.BlobHoverPreview = v);
            AddSegmented(look, "点击小球", BlobClickActions.All,
                () => Config.BlobClickAction, v => Config.BlobClickAction = v);
            AddNote(look, "直径", "100% 表示小球直径与主岛高度一致，内部状态点同步等比缩放。");
            AddDescription(look,
                "小球与主岛共用同一套玻璃调色与色散逻辑，并受动画档位、兼容模式约束："
                + "省电档关闭呼吸与录屏红点闪烁，兼容模式下完全静止以保证截图一致。");

            return page;
        }

        /// <summary>历史里的一个应用分组：应用名 + 条数，下方列出该应用的每条通知。</summary>
        private static UIElement BuildHistoryGroup(NotificationGroup group)
        {
            var container = new StackPanel { Margin = new Thickness(14, 8, 14, 0) };

            var header = new Grid();
            var name = new TextBlock
            {
                Text = group.AppName,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
            };
            header.Children.Add(name);

            var count = new TextBlock
            {
                Text = group.Items.Count + " 条",
                FontSize = 11,
                Foreground = TextSecondary,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            header.Children.Add(count);

            container.Children.Add(header);

            foreach (var item in group.Items)
            {
                var row = new Grid { Margin = new Thickness(0, 5, 0, 0) };

                var time = new TextBlock
                {
                    Text = item.TimeText,
                    FontSize = 10.5,
                    Foreground = TextSecondary,
                    Width = 40,
                    VerticalAlignment = VerticalAlignment.Top,
                };
                row.Children.Add(time);

                var text = new TextBlock
                {
                    Text = item.FullText,
                    FontSize = 11.5,
                    Foreground = TextPrimary,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(44, 0, 0, 0),
                };
                row.Children.Add(text);

                container.Children.Add(row);
            }

            return container;
        }

        private UIElement BuildMusicPage()
        {
            var page = NewPage();

            var lyrics = NewGroup(page, "歌词");
            AddToggle(lyrics, "显示歌词行",
                () => Config.LyricsEnabled, v => Config.LyricsEnabled = v);
            AddToggle(lyrics, "网易云音乐歌词源",
                () => Config.LyricsSourceNetease, v => Config.LyricsSourceNetease = v);
            AddToggle(lyrics, "QQ音乐歌词源",
                () => Config.LyricsSourceQQ, v => Config.LyricsSourceQQ = v);
            AddToggle(lyrics, "酷狗音乐歌词源",
                () => Config.LyricsSourceKugou, v => Config.LyricsSourceKugou = v);
            AddStepper(lyrics, "时间偏移 (ms)", -2000, 2000, 50, 0,
                () => Config.LyricOffsetMs, v => Config.LyricOffsetMs = (int)v);
            AddButton(lyrics, "导入 LRC 歌词…", OnImportLrc);
            AddNote(lyrics, "歌词缓存", LyricsService.LyricsDirectory);
            AddNote(lyrics, "时间偏移", "正值让歌词提前出现，用于对齐整体偏快/偏慢的歌词源");
            AddNote(lyrics, "匹配方式", "按正在播放曲目的「标题 + 歌手」自动匹配，可手动导入覆盖");

            var control = NewGroup(page, "播放控制");
            AddNote(control, "控制通道", "SMTC 系统媒体传输控件（全局会话自动扫描）");
            AddNote(control, "可用操作", "播放 / 暂停、上一首、下一首；点击岛本体 = 展开详情");
            AddNote(control, "显示时机", "仅在检测到正在播放的会话时出现；播放器退出后自动回到待机");
            AddToggle(control, "律动条跟随音乐跳动",
                () => Config.ReactiveWaveform, v => Config.ReactiveWaveform = v);
            AddNote(control, "律动条", "仅在展开面板且正在播放时采样系统输出，不录音、不落盘；关闭后竖条保持静态");

            var align = NewGroup(page, "进度对齐");
            AddDropdown(align, "音频版本预设", BuildPresetOptions(),
                () => Config.ProgressOffsetPresetId,
                v => Config.ProgressOffsetPresetId = v);
            AddNote(align, "当前播放器", _media.Profile.DisplayName);
            AddNote(align, "进度来源", _media.IsPositionEstimated
                ? "推算值（该播放器不上报进度）"
                : "播放器上报的真实进度");
            AddNote(align, "预设作用", "不同音频版本的开头长度不同，预设会把进度整体平移，歌词与进度条同步修正");
            AddDescription(align,
                "网易云音乐的 SMTC 时间轴恒为 0：Pynelith 改用播放器窗口标题变化来捕捉换歌时刻，"
                + "比元数据事件更准。若仍有几十毫秒误差，用右键「歌词提前 / 延后 200ms」微调即可。");

            return page;
        }

        /// <summary>
        /// Siri 语音助手组件设置页。
        /// 组件的全部参数都在这里：唤醒、麦克风、对话 API、语音转文字、性能与唤起方式。
        /// 程序不内置任何密钥或中转地址，API 区全部由用户自行填写。
        /// </summary>
        private UIElement BuildSiriPage()
        {
            var page = NewPage();

            var master = NewGroup(page, "组件");
            AddToggle(master, "启用 Siri 组件",
                () => _siriConfig.Enabled, v => _siriConfig.Enabled = v);
            AddDescription(master,
                "关闭后不加载唤醒模型、不占用麦克风、不监听快捷键，配置原样保留；"
                + "总开关变更需要重启 Pynelith 才会生效。");

            var wake = NewGroup(page, "语音唤醒");
            AddToggle(wake, "后台语音唤醒",
                () => _siriConfig.VoiceWakeEnabled, v => _siriConfig.VoiceWakeEnabled = v);
            AddTextBox(wake, "唤醒词",
                () => _siriConfig.WakeWord, v => _siriConfig.WakeWord = v);
            AddMicDropdown(wake);
            AddStepper(wake, "唤醒灵敏度", 0, 1, 0.05, 2,
                () => _siriConfig.WakeSensitivity, v => _siriConfig.WakeSensitivity = v);
            AddDescription(wake,
                "灵敏度越高越容易触发，也更容易误唤醒。关掉语音唤醒后，"
                + "仍可用全局快捷键或点击胶囊唤起 Siri。");

            var chat = NewGroup(page, "回复播报");
            AddToggle(chat, "朗读 Siri 的回复",
                () => _siriConfig.SpeakReplies, v => _siriConfig.SpeakReplies = v);
            AddDropdown(chat, "音色",
                new[]
                {
                    ("zh-CN-XiaoxiaoNeural", "晓晓 · 女声（推荐，最接近 Siri）"),
                    ("zh-CN-XiaoyiNeural", "晓伊 · 女声（清亮）"),
                    ("zh-CN-YunxiNeural", "云希 · 男声（年轻）"),
                    ("zh-CN-YunyangNeural", "云扬 · 男声（沉稳）"),
                    (SiriSpeaker.SystemVoice, "系统语音（离线）"),
                },
                () => _siriConfig.SpeechVoice, v => _siriConfig.SpeechVoice = v);
            AddStepper(chat, "语速 (%)", -50, 50, 5, 0,
                () => _siriConfig.SpeechRate, v => _siriConfig.SpeechRate = (int)Math.Round(v));
            AddButton(chat, "试听音色", OnPreviewSpeech);
            AddDescription(chat,
                "回复生成完成后自动朗读。在线音色使用微软神经网络语音（与 Edge 浏览器「大声朗读」同源），"
                + "无需密钥；断网或合成失败时自动改用系统离线语音，不会哑火。"
                + "重新提问、点停止或收起胶囊都会立即打断播报。");

            var chatApi = NewGroup(page, "对话 API");
            AddPasswordBox(chatApi, "API Key",
                () => _siriConfig.ChatApiKey, v => _siriConfig.ChatApiKey = v);
            AddTextBox(chatApi, "Base URL",
                () => _siriConfig.ChatBaseUrl, v => _siriConfig.ChatBaseUrl = v);
            AddTextBox(chatApi, "模型名称",
                () => _siriConfig.ChatModel, v => _siriConfig.ChatModel = v);
            AddStepper(chatApi, "上下文轮数", 0, 100, 1, 0,
                () => _siriConfig.ContextLimit, v => _siriConfig.ContextLimit = (int)Math.Round(v));
            AddDescription(chatApi,
                "兼容 OpenAI 协议的 /chat/completions 流式接口。"
                + "程序不内置任何密钥与中转地址，全部由你自行填写。");

            var asr = NewGroup(page, "语音转文字 (ASR)");
            AddPasswordBox(asr, "API Key",
                () => _siriConfig.AsrApiKey, v => _siriConfig.AsrApiKey = v);
            AddTextBox(asr, "Base URL",
                () => _siriConfig.AsrBaseUrl, v => _siriConfig.AsrBaseUrl = v);
            AddTextBox(asr, "模型名称",
                () => _siriConfig.AsrModel, v => _siriConfig.AsrModel = v);
            AddDescription(asr,
                "留空则复用上方对话 API 的地址与 Key。要求 /audio/transcriptions 接口兼容 OpenAI 协议。");

            var perf = NewGroup(page, "性能");
            AddToggle(perf, "低配 GPU 模式",
                () => _siriConfig.LowGpuMode, v => _siriConfig.LowGpuMode = v);
            AddDescription(perf,
                "一键关闭透镜的实时折射与色散（不再抓取桌面背景），只保留光带与文字，降低显存占用；"
                + "重启后生效，适合 MX330 这类低配显卡。");

            var keys = NewGroup(page, "唤起方式");
            AddToggle(keys, "全局快捷键",
                () => _siriConfig.HotkeyEnabled, v => _siriConfig.HotkeyEnabled = v);
            AddTextBox(keys, "快捷键",
                () => _siriConfig.Hotkey, v => _siriConfig.Hotkey = v);
            AddNote(keys, "格式示例", "Ctrl+Alt+S / Win+Shift+A / F9");
            AddNote(keys, "注册状态", _siri?.HotkeyStatus ?? "组件已关闭");
            AddNote(keys, "配置文件", SiriConfig.ConfigPath);
            AddButton(keys, "清空对话记录", OnClearSiriHistory);
            AddDescription(keys,
                "除快捷键外，点击胶囊右端的光点也能唤起 Siri；按一次开始收音，再按一次结束并转写。"
                + "快捷键变更后重启 Pynelith 生效；若注册状态显示被占用，换一个组合即可。");

            return page;
        }

        /// <summary>麦克风下拉：系统默认设备 + 当前可用的采集设备。</summary>
        private void AddMicDropdown(StackPanel rows)
        {
            var options = new List<(string, string)>
            {
                (string.Empty, "系统默认设备"),
            };

            foreach (string device in AudioCaptureService.ListDevices())
            {
                options.Add((device, device));
            }

            AddDropdown(rows, "麦克风", options.ToArray(),
                () => _siriConfig.MicrophoneDevice, v => _siriConfig.MicrophoneDevice = v);
        }

        /// <summary>试听当前音色：优先用组件自带的播报器，组件关闭时临时建一个。</summary>
        private void OnPreviewSpeech()
        {
            SiriSpeaker speaker = _siri?.Speaker ?? (_previewSpeaker ??= new SiriSpeaker());
            speaker.Stop();
            speaker.Speak("你好，我是派尼利斯。这是当前的播报音色，可以随时在设置里更换。",
                _siriConfig.SpeechVoice, _siriConfig.SpeechRate);
        }

        private void OnClearSiriHistory()
        {
            if (_siri != null)
            {
                _siri.ClearHistory();
            }
            else
            {
                var store = new SiriChatStore();
                store.Load();
                store.Clear();
            }

            MessageBox.Show(this, "对话记录已清空。", "Pynelith",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }

        /// <summary>进度对齐预设的下拉选项（内置预设 + 「不套用」）。</summary>
        private static (string Key, string Name)[] BuildPresetOptions()
        {
            var options = new List<(string, string)>
            {
                (string.Empty, "不套用预设"),
            };

            foreach (var preset in PlayerOffsetPresets.BuiltIn)
            {
                options.Add((preset.Id, preset.DisplayName));
            }

            return options.ToArray();
        }

        private void OnImportLrc()
        {
            if (string.IsNullOrWhiteSpace(_media.Title))
            {
                MessageBox.Show(this,
                    "请先在任意播放器播放一首歌，再把对应的 LRC 歌词导入到该曲目。",
                    "Pynelith", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "导入 LRC 歌词",
                Filter = "LRC 歌词|*.lrc;*.txt|所有文件|*.*",
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                _lyrics.ImportLrc(dialog.FileName, _media.Title, _media.Artist);
                MessageBox.Show(this,
                    string.Format("已关联到《{0}》，歌词立即生效。", _media.Title),
                    "Pynelith", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "导入失败：" + ex.Message, "Pynelith",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        #endregion

        #region 插件页

        private UIElement BuildPluginsPage()
        {
            var page = NewPage();

            var setup = NewGroup(page, "插件");
            AddButton(setup, "导入插件包…", ImportPluginPackage);
            AddTextBox(setup, "插件市场地址（留空用官方）", () => Config.PluginCatalogUrl, v => Config.PluginCatalogUrl = v);
            AddButton(setup, "刷新插件市场", () => _ = RefreshCatalogAsync());
            AddDescription(setup,
                "只支持四类插件：通知源、监控源、AI 后端、动画皮肤。导入或切换后立即生效，无需重启主程序。"
                + " 也可以把下载好的插件 zip（或已解压的插件文件夹）直接拖进本窗口安装。");

            var catalogGroup = NewGroup(page, "插件市场");
            var catalogRows = new StackPanel { Margin = new Thickness(14, 10, 14, 12) };
            _catalogStatus = new TextBlock
            {
                Text = "未获取",
                FontSize = 11,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
            };
            _catalogHost = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            catalogRows.Children.Add(_catalogStatus);
            catalogRows.Children.Add(_catalogHost);
            catalogGroup.Children.Add(catalogRows);

            var installed = NewGroup(page, "已安装插件");
            _pluginListHost = new StackPanel { Margin = new Thickness(14, 6, 14, 10) };
            installed.Children.Add(_pluginListHost);

            _refreshers.Add(RefreshPluginList);
            RefreshPluginList();
            _ = RefreshCatalogAsync();
            return page;
        }

        private void RefreshPluginList()
        {
            if (_pluginListHost == null)
            {
                return;
            }

            _pluginListHost.Children.Clear();

            IReadOnlyList<PluginDescriptor> plugins = _plugins.Plugins;
            if (plugins.Count == 0)
            {
                _pluginListHost.Children.Add(new TextBlock
                {
                    Text = "还没有安装插件。可以从上方导入 zip 包，或把插件解压到用户插件目录。",
                    FontSize = 11,
                    Foreground = TextSecondary,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 4),
                });
                return;
            }

            bool first = true;
            foreach (PluginDescriptor plugin in plugins)
            {
                if (!first)
                {
                    _pluginListHost.Children.Add(new Border
                    {
                        Height = 1,
                        Background = DividerBrush,
                    });
                }

                first = false;
                _pluginListHost.Children.Add(BuildPluginRow(plugin));
            }
        }

        private UIElement BuildPluginRow(PluginDescriptor plugin)
        {
            var grid = new Grid { MinHeight = 54 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 7, 8, 7),
            };
            left.Children.Add(new TextBlock
            {
                Text = plugin.Manifest.Name + "  v" + plugin.Manifest.Version,
                FontSize = 13,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            string state = plugin.State switch
            {
                PluginState.Loaded => string.Format("已加载 · {0:0.0} ms", plugin.LoadMilliseconds),
                PluginState.Failed => "加载失败",
                PluginState.Invalid => "插件清单无效",
                _ => "已禁用",
            };
            left.Children.Add(new TextBlock
            {
                Text = KindText(plugin.Manifest.Kind) + " · " + state,
                FontSize = 11,
                Foreground = TextSecondary,
                Margin = new Thickness(0, 2, 0, 0),
            });

            if (!string.IsNullOrEmpty(plugin.Manifest.Description))
            {
                left.Children.Add(new TextBlock
                {
                    Text = plugin.Manifest.Description,
                    FontSize = 11,
                    Foreground = TextSecondary,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }

            if (!string.IsNullOrEmpty(plugin.Error))
            {
                left.Children.Add(new TextBlock
                {
                    Text = plugin.Error,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x69, 0x61)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }

            grid.Children.Add(left);

            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var toggle = new CheckBox
            {
                Style = (Style)FindResource("IosToggle"),
                IsChecked = plugin.State == PluginState.Loaded,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };
            string id = plugin.Manifest.Id;
            toggle.Click += (_, _) =>
            {
                if (_loading)
                {
                    return;
                }

                _plugins.SetEnabled(id, toggle.IsChecked == true);
                RefreshPluginList();
            };
            right.Children.Add(toggle);

            var uninstall = new Button
            {
                Content = "卸载",
                Cursor = Cursors.Hand,
                Foreground = TextPrimary,
                FontSize = 11,
                Padding = new Thickness(10, 4, 10, 4),
                VerticalAlignment = VerticalAlignment.Center,
                Template = DarkButtonTemplate(),
            };
            uninstall.Click += (_, _) =>
            {
                if (_plugins.Uninstall(id))
                {
                    RefreshPluginList();
                }
            };
            right.Children.Add(uninstall);

            Grid.SetColumn(right, 1);
            grid.Children.Add(right);
            return grid;
        }

        private static string KindText(PluginKind kind) => kind switch
        {
            PluginKind.NotificationSource => "通知源",
            PluginKind.MonitorSource => "监控源",
            PluginKind.AiBackend => "AI 后端",
            PluginKind.Skin => "动画皮肤",
            _ => "未知类型",
        };

        private void ImportPluginPackage()
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择插件包",
                Filter = "插件包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            PluginImportResult result = PluginInstaller.ImportZip(dialog.FileName, _plugins.UserPluginRoot);
            if (!result.Success)
            {
                ShowCatalogStatus("导入失败：" + result.Error);
                return;
            }

            // 重新扫描全部插件：同 id 的用户版本会覆盖内置版本，新插件立即装载
            _plugins.LoadAll();
            RefreshPluginList();
            ShowCatalogStatus("已导入 " + result.PluginId + "，无需重启已生效");
        }

        /// <summary>从拖拽数据里挑出可安装的条目：.zip 包或含 plugin.json 的目录。</summary>
        private static List<string> GetDroppedPluginPaths(IDataObject? data)
        {
            var result = new List<string>();

            if (data == null || !data.GetDataPresent(DataFormats.FileDrop))
            {
                return result;
            }

            if (data.GetData(DataFormats.FileDrop) is not string[] paths)
            {
                return result;
            }

            foreach (string path in paths)
            {
                if (Directory.Exists(path))
                {
                    result.Add(path);
                }
                else if (File.Exists(path) &&
                         string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(path);
                }
            }

            return result;
        }

        private void OnPluginDragOver(object sender, DragEventArgs e)
        {
            e.Effects = GetDroppedPluginPaths(e.Data).Count > 0
                ? DragDropEffects.Copy
                : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnPluginDrop(object sender, DragEventArgs e)
        {
            List<string> paths = GetDroppedPluginPaths(e.Data);
            if (paths.Count == 0)
            {
                return;
            }

            var installed = new List<string>();
            var failed = new List<string>();

            foreach (string path in paths)
            {
                PluginImportResult result = Directory.Exists(path)
                    ? PluginInstaller.ImportDirectory(path, _plugins.UserPluginRoot)
                    : PluginInstaller.ImportZip(path, _plugins.UserPluginRoot);

                if (result.Success)
                {
                    installed.Add(result.PluginId);
                }
                else
                {
                    failed.Add(Path.GetFileName(path) + "：" + result.Error);
                }
            }

            if (installed.Count > 0)
            {
                // 与导入按钮同一路径：重新扫描后立即装载，无需重启
                _plugins.LoadAll();
                RefreshPluginList();
            }

            // 切到插件页，让用户直接看到安装结果
            SelectPage("plugins");

            if (failed.Count == 0)
            {
                ShowCatalogStatus("已导入 " + string.Join("、", installed) + "，无需重启已生效");
            }
            else
            {
                ShowCatalogStatus("部分导入失败：" + string.Join("；", failed));
            }

            e.Handled = true;
        }

        private async Task RefreshCatalogAsync()
        {
            if (_catalogHost == null)
            {
                return;
            }

            ShowCatalogStatus("正在获取插件市场…");

            PluginCatalogResult result = await _pluginCatalog
                .GetCatalogAsync(Config.PluginCatalogUrl, CancellationToken.None);

            _catalogHost.Children.Clear();

            if (!string.IsNullOrEmpty(result.Message))
            {
                ShowCatalogStatus(result.Message);
            }
            else
            {
                ShowCatalogStatus(result.Entries.Count == 0
                    ? "插件市场暂无内容"
                    : "共 " + result.Entries.Count + " 个插件");
            }

            foreach (PluginCatalogEntry entry in result.Entries)
            {
                _catalogHost.Children.Add(BuildCatalogRow(entry));
            }
        }

        private UIElement BuildCatalogRow(PluginCatalogEntry entry)
        {
            var grid = new Grid { MinHeight = 48, Margin = new Thickness(0, 4, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = entry.Name + "  v" + entry.Version,
                FontSize = 12.5,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            left.Children.Add(new TextBlock
            {
                Text = KindText(entry.Kind) + " · " + entry.Description,
                FontSize = 11,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
            });
            grid.Children.Add(left);

            var install = new Button
            {
                Content = "安装",
                Cursor = Cursors.Hand,
                Foreground = TextPrimary,
                FontSize = 11,
                Padding = new Thickness(12, 4, 12, 4),
                VerticalAlignment = VerticalAlignment.Center,
                Template = DarkButtonTemplate(),
            };
            install.Click += (_, _) => _ = InstallFromCatalogAsync(entry);
            Grid.SetColumn(install, 1);
            grid.Children.Add(install);

            return grid;
        }

        private async Task InstallFromCatalogAsync(PluginCatalogEntry entry)
        {
            ShowCatalogStatus("正在下载 " + entry.Name + "…");

            string? zipPath = await _pluginCatalog.DownloadAsync(entry, CancellationToken.None);
            if (zipPath == null)
            {
                ShowCatalogStatus("下载失败或 SHA-256 校验不通过：" + entry.Name);
                return;
            }

            PluginImportResult result = PluginInstaller.ImportZip(zipPath, _plugins.UserPluginRoot);
            try
            {
                System.IO.File.Delete(zipPath);
            }
            catch (Exception)
            {
                // 临时文件清理失败不影响安装结果
            }

            if (!result.Success)
            {
                ShowCatalogStatus("安装失败：" + result.Error);
                return;
            }

            _plugins.LoadAll();
            RefreshPluginList();
            ShowCatalogStatus("已安装 " + entry.Name + "，无需重启已生效");
        }

        private void ShowCatalogStatus(string text)
        {
            if (_catalogStatus != null)
            {
                _catalogStatus.Text = text;
            }
        }

        #endregion

        #region 行控件

        private static StackPanel NewPage() => new StackPanel { Margin = new Thickness(0, 0, 0, 8) };

        #region 设置搜索

        /// <summary>搜索框文本变化：切换占位文字并即时过滤当前页。</summary>
        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            _searchQuery = SearchBox.Text ?? string.Empty;
            SearchPlaceholder.Visibility = _searchQuery.Length == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            ApplySearchFilter();
        }

        /// <summary>
        /// 按关键词过滤当前页：页面结构为「分组标题 TextBlock + 卡片 Border(内含 rows)」交替，
        /// 逐行匹配文字，没匹配的分组整块隐藏；一个都没匹配时显示空状态。
        /// 清空关键词后全部恢复。
        /// </summary>
        private void ApplySearchFilter()
        {
            if (!_pages.TryGetValue(_currentPage, out UIElement? page) || page is not StackPanel panel)
            {
                return;
            }

            string query = _searchQuery.Trim();
            bool searching = query.Length > 0;
            bool anyVisible = false;

            for (int i = 0; i + 1 < panel.Children.Count; i += 2)
            {
                if (panel.Children[i] is not TextBlock header || panel.Children[i + 1] is not Border card)
                {
                    continue;
                }

                if (card.Child is not StackPanel rows)
                {
                    continue;
                }

                bool groupVisible = false;
                foreach (UIElement child in rows.Children)
                {
                    if (!searching)
                    {
                        child.Visibility = Visibility.Visible;
                        groupVisible = true;
                        continue;
                    }

                    // 行间分隔线（Height=1 的空 Border）在搜索时一律收起，避免露出孤立细线。
                    if (child is Border { Child: null, Height: <= 1 })
                    {
                        child.Visibility = Visibility.Collapsed;
                        continue;
                    }

                    bool match = ContainsText(child, query);
                    child.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    groupVisible |= match;
                }

                header.Visibility = groupVisible ? Visibility.Visible : Visibility.Collapsed;
                card.Visibility = groupVisible ? Visibility.Visible : Visibility.Collapsed;
                anyVisible |= groupVisible;
            }

            if (_emptyNotice != null)
            {
                _emptyNotice.Visibility = searching && !anyVisible
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        /// <summary>递归拼接元素内全部 TextBlock 文本，判断是否包含关键词（不区分大小写）。</summary>
        private static bool ContainsText(DependencyObject node, string query)
        {
            if (node is TextBlock text && !string.IsNullOrEmpty(text.Text)
                && text.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                if (ContainsText(System.Windows.Media.VisualTreeHelper.GetChild(node, i), query))
                {
                    return true;
                }
            }

            return false;
        }

        #endregion

        private StackPanel NewGroup(StackPanel page, string header)
        {
            page.Children.Add(new TextBlock
            {
                Text = header,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                Margin = new Thickness(2, 16, 0, 6),
            });

            var rows = new StackPanel();
            var card = new Border
            {
                Background = CardBrush,
                CornerRadius = new CornerRadius(10),
                Child = rows,
            };

            page.Children.Add(card);
            return rows;
        }

        private Grid NewRow(StackPanel rows, string label, Func<bool>? isModified = null, Action? onReset = null)
        {
            if (rows.Children.Count > 0)
            {
                rows.Children.Add(new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(14, 0, 0, 0) });
            }

            var row = new Grid { MinHeight = 42, Margin = new Thickness(14, 0, 14, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var labelText = new TextBlock
            {
                Text = label,
                FontSize = 13,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var labelHost = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            labelHost.Children.Add(labelText);
            row.Children.Add(labelHost);

            // 「已修改」标记 + 单行恢复默认：只在调用方给出默认值的行上出现（设置页要求 9）。
            if (isModified != null && onReset != null)
            {
                var marker = new Button
                {
                    Content = "↺",
                    FontSize = 12,
                    Width = 18,
                    Height = 18,
                    Padding = new Thickness(0),
                    Margin = new Thickness(6, 0, 0, 0),
                    Cursor = Cursors.Hand,
                    Focusable = false,
                    Foreground = AccentBrush,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    ToolTip = "恢复默认值",
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed,
                };
                marker.Click += (_, _) =>
                {
                    onReset();
                    RefreshAllControls();
                };

                labelHost.Children.Add(marker);
                _refreshers.Add(() => marker.Visibility = isModified() ? Visibility.Visible : Visibility.Collapsed);
            }

            rows.Children.Add(row);
            return row;
        }

        /// <summary>重新执行所有控件的刷新（单项恢复默认后同步行标记 / 联动状态）。</summary>
        private void RefreshAllControls()
        {
            bool wasLoading = _loading;
            _loading = true;
            foreach (Action refresh in _refreshers)
            {
                refresh();
            }

            _loading = wasLoading;
        }

        private void AddToggle(StackPanel rows, string label, Func<bool> read, Action<bool> write, bool? resetTo = null)
        {
            Func<bool>? modified = resetTo.HasValue ? () => read() != resetTo.Value : null;
            Action? reset = resetTo.HasValue ? () => write(resetTo.Value) : null;
            var row = NewRow(rows, label, modified, reset);

            var toggle = new CheckBox { Style = (Style)FindResource("IosToggle"), VerticalAlignment = VerticalAlignment.Center };
            toggle.Checked += (_, _) => { if (!_loading) write(true); };
            toggle.Unchecked += (_, _) => { if (!_loading) write(false); };
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);

            _refreshers.Add(() => toggle.IsChecked = read());
        }

        private void AddButton(StackPanel rows, string label, Action onClick)
        {
            var row = NewRow(rows, label);

            var button = new Button
            {
                Content = label,
                Cursor = Cursors.Hand,
                Foreground = TextPrimary,
                FontSize = 12,
                Padding = new Thickness(14, 5, 14, 5),
                VerticalAlignment = VerticalAlignment.Center,
                Template = DarkButtonTemplate(),
            };
            button.Click += (_, _) => onClick();

            Grid.SetColumn(button, 1);
            row.Children.Add(button);
        }

        /// <summary>分段选择器（主题切换用）：一组互斥按钮，选中项高亮。</summary>
        private void AddSegmented(
            StackPanel rows,
            string label,
            (string Key, string Name)[] options,
            Func<string> read,
            Action<string> write,
            string? resetTo = null)
        {
            Func<bool>? modified = resetTo != null
                ? () => !string.Equals(read(), resetTo, StringComparison.Ordinal)
                : null;
            Action? reset = resetTo != null ? () => write(resetTo) : null;
            var row = NewRow(rows, label, modified, reset);

            var group = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var buttons = new List<(Button Button, string Key)>();

            foreach (var option in options)
            {
                string key = option.Key;
                var button = new Button
                {
                    Content = option.Name,
                    FontSize = 11.5,
                    Foreground = TextPrimary,
                    Cursor = Cursors.Hand,
                    Margin = new Thickness(0, 0, 4, 0),
                    Padding = new Thickness(0),
                    Template = SegmentButtonTemplate(),
                };

                button.Click += (_, _) =>
                {
                    if (!_loading)
                    {
                        write(key);
                    }

                    RefreshSegments(buttons, read);
                };

                group.Children.Add(button);
                buttons.Add((button, key));
            }

            Grid.SetColumn(group, 1);
            row.Children.Add(group);

            RefreshSegments(buttons, read);
            _refreshers.Add(() => RefreshSegments(buttons, read));
        }

        private void RefreshSegments(List<(Button Button, string Key)> buttons, Func<string> read)
        {
            string current = read();
            foreach (var item in buttons)
            {
                item.Button.Background = string.Equals(item.Key, current, StringComparison.Ordinal)
                    ? AccentBrush
                    : FieldBrush;
            }
        }

        private static ControlTemplate SegmentButtonTemplate()
        {
            var factory = new FrameworkElementFactory(typeof(Border));
            factory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            factory.SetValue(Border.PaddingProperty, new Thickness(11, 4, 11, 4));
            factory.SetValue(Border.BackgroundProperty,
                new TemplateBindingExtension(Control.BackgroundProperty));

            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            factory.AppendChild(content);

            var template = new ControlTemplate(typeof(Button)) { VisualTree = factory };

            var hover = new Trigger
            {
                Property = UIElement.IsMouseOverProperty,
                Value = true,
            };
            hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.82));
            template.Triggers.Add(hover);

            return template;
        }

        private static ControlTemplate DarkButtonTemplate()
        {
            var factory = new FrameworkElementFactory(typeof(Border));
            factory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            factory.SetValue(Border.BackgroundProperty, FieldBrush);
            factory.SetValue(Border.PaddingProperty, new Thickness(14, 5, 14, 5));

            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            factory.AppendChild(content);

            var template = new ControlTemplate(typeof(Button)) { VisualTree = factory };

            var hover = new Trigger
            {
                Property = UIElement.IsMouseOverProperty,
                Value = true,
            };
            hover.Setters.Add(new Setter(Border.BackgroundProperty,
                new SolidColorBrush(Color.FromArgb(0xFF, 0x38, 0x38, 0x40))));
            template.Triggers.Add(hover);

            var pressed = new Trigger
            {
                Property = ButtonBase.IsPressedProperty,
                Value = true,
            };
            pressed.Setters.Add(new Setter(Border.BackgroundProperty,
                new SolidColorBrush(Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1F))));
            template.Triggers.Add(pressed);

            return template;
        }

        private void AddStepper(
            StackPanel rows,
            string label,
            double min,
            double max,
            double step,
            int decimals,
            Func<double> read,
            Action<double> write,
            string suffix = "",
            double? resetTo = null)
        {
            Func<bool>? modified = resetTo.HasValue
                ? () => Math.Abs(read() - resetTo.Value) > 1e-6
                : null;
            Action? reset = resetTo.HasValue ? () => write(resetTo.Value) : null;
            var row = NewRow(rows, label, modified, reset);

            var valueText = new TextBlock
            {
                FontSize = 12.5,
                Foreground = TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };

            var field = new Border
            {
                Width = 74,
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Background = FieldBrush,
                Child = valueText,
            };

            var up = new RepeatButton { Style = (Style)FindResource("StepButton"), Content = "▲" };
            var down = new RepeatButton { Style = (Style)FindResource("StepButton"), Content = "▼" };
            up.Delay = 400;
            up.Interval = 80;
            down.Delay = 400;
            down.Interval = 80;

            var buttons = new StackPanel { Margin = new Thickness(6, 0, 0, 0) };
            buttons.Children.Add(up);
            buttons.Children.Add(new Border { Height = 2 });
            buttons.Children.Add(down);

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(field);
            right.Children.Add(buttons);

            Grid.SetColumn(right, 1);
            row.Children.Add(right);

            double current = Math.Clamp(read(), min, max);

            void Commit(double value)
            {
                current = Math.Clamp(Math.Round(value / step) * step, min, max);
                valueText.Text = current.ToString("F" + decimals) + suffix;

                if (!_loading)
                {
                    write(current);
                }
            }

            up.Click += (_, _) => Commit(current + step);
            down.Click += (_, _) => Commit(current - step);

            _refreshers.Add(() =>
            {
                current = Math.Clamp(read(), min, max);
                valueText.Text = current.ToString("F" + decimals) + suffix;
            });
        }

        private void AddNote(StackPanel rows, string label, string note)
        {
            var row = NewRow(rows, label);

            var noteText = new TextBlock
            {
                Text = note,
                FontSize = 11,
                Foreground = TextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 380,
            };
            Grid.SetColumn(noteText, 1);
            row.Children.Add(noteText);
        }

        /// <summary>单行文本输入（右侧圆角输入框），失焦前实时写回。</summary>
        private void AddTextBox(StackPanel rows, string label, Func<string> read, Action<string> write)
        {
            var row = NewRow(rows, label);

            var box = new TextBox
            {
                Width = 210,
                FontSize = 12,
                Foreground = TextPrimary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CaretBrush = Brushes.White,
                Padding = new Thickness(8, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            box.TextChanged += (_, _) =>
            {
                if (!_loading)
                {
                    write(box.Text);
                }
            };

            var frame = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(6),
                Background = FieldBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Child = box,
            };

            Grid.SetColumn(frame, 1);
            row.Children.Add(frame);

            _refreshers.Add(() => box.Text = read());
        }

        /// <summary>密钥输入（掩码显示），与文本输入共用同一套外观。</summary>
        private void AddPasswordBox(StackPanel rows, string label, Func<string> read, Action<string> write)
        {
            var row = NewRow(rows, label);

            var box = new PasswordBox
            {
                Width = 210,
                FontSize = 12,
                Foreground = TextPrimary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CaretBrush = Brushes.White,
                Padding = new Thickness(8, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            box.PasswordChanged += (_, _) =>
            {
                if (!_loading)
                {
                    write(box.Password);
                }
            };

            var frame = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(6),
                Background = FieldBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Child = box,
            };

            Grid.SetColumn(frame, 1);
            row.Children.Add(frame);

            _refreshers.Add(() => box.Password = read());
        }

        /// <summary>
        /// 下拉选择器：一组互斥选项，选中项即当前值。
        /// 用于「进度对齐预设」这类有若干候选项的设置。
        /// </summary>
        private void AddDropdown(
            StackPanel rows,
            string label,
            (string Key, string Name)[] options,
            Func<string> read,
            Action<string> write)
        {
            var row = NewRow(rows, label);

            var combo = new ComboBox
            {
                MinWidth = 150,
                FontSize = 12,
                Style = (Style)FindResource("DarkCombo"),
                VerticalAlignment = VerticalAlignment.Center,
            };

            foreach (var option in options)
            {
                combo.Items.Add(new ComboBoxItem { Content = option.Name, Tag = option.Key });
            }

            combo.SelectionChanged += (_, _) =>
            {
                if (_loading)
                {
                    return;
                }

                if (combo.SelectedItem is ComboBoxItem item && item.Tag is string key)
                {
                    write(key);
                }
            };

            Grid.SetColumn(combo, 1);
            row.Children.Add(combo);

            void Refresh()
            {
                string current = read();
                foreach (var item in combo.Items)
                {
                    if (item is ComboBoxItem entry && entry.Tag is string key
                        && string.Equals(key, current, StringComparison.Ordinal))
                    {
                        combo.SelectedItem = entry;
                        return;
                    }
                }

                combo.SelectedIndex = -1;
            }

            Refresh();
            _refreshers.Add(Refresh);
        }

        /// <summary>开关下方的整行说明文字（不占行标题列，与系统设置的分组说明一致）。</summary>
        private void AddDescription(StackPanel rows, string text)
        {
            rows.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 11,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 16,
                Margin = new Thickness(14, -8, 14, 12),
            });
        }

        #endregion

        private void OnReset(object sender, MouseButtonEventArgs e)
        {
            _loading = true;

            // 「恢复默认设置」只重置当前分页所属的配置，避免在 Siri 页把岛的主题一起清掉。
            if (_currentPage == "siri")
            {
                _siriConfig.ResetToDefaults();
            }
            else
            {
                Config.ResetToDefaults();
            }

            foreach (Action refresh in _refreshers)
            {
                refresh();
            }

            _loading = false;
        }

        protected override void OnClosed(EventArgs e)
        {
            _service.SaveNow();
            _siriConfig.Save();
            base.OnClosed(e);
        }
    }
}
