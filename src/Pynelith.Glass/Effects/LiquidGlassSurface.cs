using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Pynelith.Glass.Backdrop;
using Pynelith.Glass.Interop;

namespace Pynelith.Glass.Effects
{
    /// <summary>一次背景读数（与 @myna/liquidglass 的 GlassReading 对应）。</summary>
    public readonly struct GlassReading
    {
        public GlassReading(double luminance, double busyness, bool darkGlass, double tintAmount)
        {
            Luminance = luminance;
            Busyness = busyness;
            DarkGlass = darkGlass;
            TintAmount = tintAmount;
        }

        /// <summary>背景平均相对亮度 0..1。</summary>
        public double Luminance { get; }

        /// <summary>背景亮度离散度 0..1，越大越"花"。</summary>
        public double Busyness { get; }

        /// <summary>true = 深色玻璃（背景暗，用浅色墨）；false = 浅色玻璃（深色墨）。</summary>
        public bool DarkGlass { get; }

        /// <summary>实际施加的着色透明度 0..1。</summary>
        public double TintAmount { get; }
    }

    /// <summary>
    /// 把液态玻璃效果安装到任意 FrameworkElement —— 六层材质（视频《我复刻了真正的液态玻璃！》）。
    ///
    /// 工作原理：
    /// 1. 定时抓取元素背后的屏幕像素（GDI BitBlt 独立工作线程，复用缓冲）；
    /// 2. 着色器按视频六层渲染：模糊与提亮 → 边缘折射（44px/1.1倍/±15%色散）→ 着色 → 边缘光；
    ///    投影（0 0 0 .5px 6% + 0 6px 24px 8%）由注入的 WPF 图层绘制；
    /// 3. 每帧采样背景平均亮度与 busyness：着色透明度按 busyness 在 6%–22%（浅）/16%–38%（深）间自动加厚，
    ///    平均亮度 0.47/0.53 滞回切换深/浅玻璃并触发 <see cref="ReadingChanged"/> 让宿主切换文字墨色；
    /// 4. 宿主窗口以 WDA_EXCLUDEFROMCAPTURE 排除自身，避免自采样反馈；
    /// 5. 采样不可用时退化为静态玻璃片（仍有投影、着色、边缘光，无折射）。
    ///
    /// 传入 Panel（Grid/Canvas）时，模块会在底层注入「投影层 + 玻璃层 + 轮廓亮线层」，
    /// 原有子元素照常显示在玻璃之上。
    /// </summary>
    public sealed class LiquidGlassSurface : IDisposable
    {
        /// <summary>液态玻璃外观参数（默认值取自视频推荐参数 / @myna/liquidglass 0.3.0）。</summary>
        public sealed class LiquidGlassStyle
        {
            /// <summary>圆角半径（DIP）。</summary>
            public double CornerRadius { get; set; } = 46;

            /// <summary>边缘折射带宽度（DIP），视频推荐 44px。</summary>
            public double RimWidth { get; set; } = LiquidGlassMaterial.Rim;

            /// <summary>边缘偏移倍数（相对边宽），视频推荐 1.1。</summary>
            public double Refraction { get; set; } = LiquidGlassMaterial.Refraction;

            /// <summary>折射衰减指数。</summary>
            public double Falloff { get; set; } = LiquidGlassMaterial.Falloff;

            /// <summary>中心放大比例。</summary>
            public double Magnify { get; set; } = LiquidGlassMaterial.Magnify;

            /// <summary>RGB 色散 ÷15%。</summary>
            public double Dispersion { get; set; } = LiquidGlassMaterial.Dispersion;

            /// <summary>背景模糊半径（DIP），视频推荐 2px。</summary>
            public double BlurRadius { get; set; } = LiquidGlassMaterial.Blur;

            /// <summary>着色透明度是否按背景 busyness 自动调整（浅 6%–22% / 深 16%–38%）。</summary>
            public bool AutoTint { get; set; } = true;

            /// <summary>AutoTint = false 时使用的固定着色透明度。</summary>
            public double FixedTintAmount { get; set; } = LiquidGlassMaterial.TintDarkMin;

            /// <summary>
            /// 染色程度 0..1：在保持液态玻璃（折射 / 模糊 / 内发光 / 边缘亮线）的前提下把玻璃压向黑色，
            /// 1 = 最大 85% 黑（<see cref="LiquidGlassMaterial.DarkenMax"/>）。抓屏与静态底图模式都生效。
            /// </summary>
            public double Darken { get; set; }

            /// <summary>
            /// 边缘 Fresnel 高光强度 0..1（越贴近轮廓越亮、迎光侧更强）。
            /// 默认 0 = 关闭，保持视频六层原版材质；由设置页「边缘高光」滑杆打开。
            /// </summary>
            public double Fresnel { get; set; }

            /// <summary>文字墨色是否按背景平均亮度自动切换（0.47/0.53 滞回）。</summary>
            public bool AutoInk { get; set; } = true;

            /// <summary>AutoInk = false 时固定玻璃明暗：true = 深色玻璃（浅墨），false = 浅色玻璃（深墨）。</summary>
            public bool DarkGlass { get; set; }

            /// <summary>表面整体不透明度 0..1（兼容 / 免抓屏主题可略低让桌面透出）。</summary>
            public double SurfaceOpacity { get; set; } = 1.0;

            /// <summary>是否绘制视频第 1 层投影（0 0 0 .5px 6% + 0 6px 24px 8%）。</summary>
            public bool AddOuterShadow { get; set; } = true;

            /// <summary>
            /// 不抓屏时玻璃层的静态底图（纯黑 / 磨砂 / 兼容模式使用）。
            /// 为空时使用默认的深色渐变。
            /// </summary>
            public Brush? StaticBackdrop { get; set; }

            /// <summary>
            /// 抓屏余量（DIP）：边缘折射最大位移约 1.1×44≈48px，加模糊采样后至少 64。
            /// </summary>
            public double CaptureMargin { get; set; } = 72;

            /// <summary>抓屏图像降采样倍率：保持 1 以保留边缘折射清晰度。</summary>
            public int BackdropDownscale { get; set; } = 1;

            /// <summary>屏幕采样帧率，默认 24。</summary>
            public int FramesPerSecond { get; set; } = 24;

            /// <summary>关闭后不做屏幕采样（仅静态玻璃外观，无背景折射）。</summary>
            public bool UseScreenBackdrop { get; set; } = true;

            /// <summary>
            /// 是否把宿主窗口排除出截屏/录屏。
            /// 默认 true；设为 false 时采样会用遮罩抹掉玻璃自身，保证折射一致又能在录屏里看到。
            /// </summary>
            public bool ExcludeFromCapture { get; set; } = true;
        }

        private readonly FrameworkElement _target;
        private readonly FrameworkElement _surface;
        private readonly Border? _injectedLayer;
        private readonly Border? _shadowLayer;
        private readonly Panel? _shadowParent;
        private readonly Border? _hairlineLayer;
        private readonly LiquidGlassEffect _effect;
        private readonly LiquidGlassStyle _style;

        private Window? _window;
        private ScreenSampler? _sampler;
        private DispatcherTimer? _timer;
        private bool _displayAffinityApplied;
        private bool _screenBackdropActive;
        private bool _usesScreenBackdrop;
        private bool _disposed;

        // 06 文字着色：墨色状态机（滞回）。_inkIsDark = 浅色玻璃（深色墨）。
        private bool _inkIsDark = true;
        private bool _stateApplied;
        private bool _appliedDarkGlass;
        private double _appliedTint = -1;

        // 染色程度 0..1（与着色器 Darken 常量对应）
        private double _darken;

        // 抓屏缓冲容量（设备像素），只增不减，避免形变过程中反复重建纹理
        private int _captureCapacityWidth;
        private int _captureCapacityHeight;

        /// <summary>
        /// 背景读数变化（着色透明度 / 墨色切换）。每帧可能触发，宿主应做轻量更新。
        /// 无屏幕采样时不会触发。
        /// </summary>
        public event Action<GlassReading>? ReadingChanged;

        private LiquidGlassSurface(FrameworkElement target, LiquidGlassStyle style)
        {
            _target = target;
            _style = style;

            // ShaderEffect 会用自身输入替换元素的全部绘制内容，
            // 因此当目标是面板（Grid/Canvas 等）时，在底层插入专用玻璃层，
            // 面板原有的子元素继续显示在玻璃之上。
            if (target is Panel panel)
            {
                // 01 投影层：8% 黑剪影 + 向下 6px、24px 模糊的 8% 黑投影；0.5px 6% 黑描边单独一层。
                // 投影必须画在元素外侧：如果目标自身被父级 Clip 裁成胶囊形（灵动岛 CapsuleHost），
                // 投影层就插到父面板里、与目标同尺寸同对齐，位于目标正下方。
                if (style.AddOuterShadow)
                {
                    var shadowBrush = new SolidColorBrush(Color.FromArgb(0x14, 0x00, 0x00, 0x00));
                    shadowBrush.Freeze();
                    _shadowLayer = new Border
                    {
                        Background = shadowBrush,
                        IsHitTestVisible = false,
                        Effect = new DropShadowEffect
                        {
                            Color = Colors.Black,
                            BlurRadius = LiquidGlassMaterial.ShadowBlur,
                            ShadowDepth = LiquidGlassMaterial.ShadowDepth,
                            Direction = 270,
                            Opacity = 1.0,
                            RenderingBias = RenderingBias.Performance,
                        },
                    };

                    if (target.Parent is Panel parentPanel)
                    {
                        _shadowParent = parentPanel;
                        _shadowLayer.HorizontalAlignment = target.HorizontalAlignment;
                        _shadowLayer.VerticalAlignment = target.VerticalAlignment;
                        _shadowLayer.Margin = target.Margin;
                        BindingOperations.SetBinding(_shadowLayer, FrameworkElement.WidthProperty,
                            new Binding(nameof(FrameworkElement.Width)) { Source = target, Mode = BindingMode.OneWay });
                        BindingOperations.SetBinding(_shadowLayer, FrameworkElement.HeightProperty,
                            new Binding(nameof(FrameworkElement.Height)) { Source = target, Mode = BindingMode.OneWay });
                        int index = parentPanel.Children.IndexOf(target);
                        parentPanel.Children.Insert(index >= 0 ? index : 0, _shadowLayer);
                    }
                    else
                    {
                        panel.Children.Insert(0, _shadowLayer);
                    }
                }

                _injectedLayer = new Border
                {
                    // 必须有实际绘制，否则 WPF 不会执行 Effect。
                    Background = style.UseScreenBackdrop
                        ? new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
                        : (style.StaticBackdrop ?? CreateStaticGlassBrush()),
                    IsHitTestVisible = false,
                };
                panel.Children.Insert(
                    _shadowLayer != null && ReferenceEquals(_shadowLayer.Parent, panel) ? 1 : 0,
                    _injectedLayer);
                _surface = _injectedLayer;

                if (style.AddOuterShadow)
                {
                    var hairlineBrush = new SolidColorBrush(LiquidGlassMaterial.HairlineColor);
                    hairlineBrush.Freeze();
                    _hairlineLayer = new Border
                    {
                        Background = Brushes.Transparent,
                        BorderBrush = hairlineBrush,
                        BorderThickness = new Thickness(LiquidGlassMaterial.HairlineThickness),
                        IsHitTestVisible = false,
                    };
                    panel.Children.Insert(panel.Children.IndexOf(_injectedLayer) + 1, _hairlineLayer);
                }
            }
            else
            {
                _surface = target;
            }

            _effect = new LiquidGlassEffect
            {
                // 采样器默认先用元素自身内容；启用屏幕采样后替换为 ImageBrush。
                Input = ShaderEffect.ImplicitInput,
                CornerRadius = style.CornerRadius,
                RimWidth = style.RimWidth,
                Refraction = style.Refraction,
                Falloff = style.Falloff,
                Magnify = style.Magnify,
                Dispersion = style.Dispersion,
                BlurRadius = style.BlurRadius,
                SurfaceOpacity = style.SurfaceOpacity,
                Darken = Math.Clamp(style.Darken, 0, 1) * LiquidGlassMaterial.DarkenMax,
                Fresnel = Math.Clamp(style.Fresnel, 0, 1),
            };
            _darken = Math.Clamp(style.Darken, 0, 1);

            // 初始墨色/着色：无采样时用固定值；有采样时等第一帧读数再按 busyness 更新。
            bool initialDark = style.AutoInk ? false : style.DarkGlass;
            _inkIsDark = !initialDark;
            ApplyGlassState(initialDark, style.AutoTint
                ? LiquidGlassMaterial.AutoTint(0, initialDark)
                : style.FixedTintAmount);

            _surface.Effect = _effect;
            _surface.SizeChanged += OnTargetSizeChanged;
            _effect.UpdateLayout(_surface.ActualWidth, _surface.ActualHeight, GetDpiScale());
            SyncGeometry();

            // 屏幕采样与「是否排除出捕获」解耦：
            // - 排除捕获（常规模式）：抓屏里没有自己，边缘折射直接拿到真实桌面；
            // - 不排除（录屏兼容模式）：抓屏里包含自己，采样时用遮罩把自己抹掉。
            _usesScreenBackdrop = style.UseScreenBackdrop;
            if (style.UseScreenBackdrop)
            {
                AttachScreenBackdrop();
            }
            else
            {
                // 无采样：输入就是元素自身的静态底图，按 1:1 采样。
                if (_injectedLayer != null)
                {
                    _injectedLayer.Background = style.StaticBackdrop ?? CreateStaticGlassBrush();
                }

                SyncGeometry();
            }
        }

        public static LiquidGlassSurface Install(FrameworkElement target, LiquidGlassStyle? style = null)
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            return new LiquidGlassSurface(target, style ?? new LiquidGlassStyle());
        }

        /// <summary>动态调整效果参数（须在 UI 线程调用）。</summary>
        public void Update(Action<LiquidGlassEffect> configure)
        {
            configure?.Invoke(_effect);
            SyncGeometry();
        }

        /// <summary>
        /// 染色程度 0..1：在保持液态玻璃（折射 / 模糊 / 内发光 / 边缘亮线）的前提下把玻璃压向黑色，
        /// 1 = 最大 85% 黑。抓屏模式与兼容 / 纯黑 / 磨砂的静态底图模式都生效。
        /// </summary>
        public double Darken
        {
            get => _darken;
            set
            {
                double darken = Math.Clamp(value, 0, 1);
                if (Math.Abs(darken - _darken) < 0.001)
                {
                    return;
                }

                _darken = darken;
                _effect.Darken = darken * LiquidGlassMaterial.DarkenMax;
                SyncGeometry();
            }
        }

        /// <summary>当前是否真正在做屏幕背景采样（其余情况为降级模式）。</summary>
        public bool IsScreenBackdropActive => _screenBackdropActive;

        /// <summary>
        /// 整体不透明度 0..1。
        /// 供宿主在别的视觉层接管胶囊时（如 Siri 透镜展开）整块淡出玻璃，
        /// 淡到 0 时同时停掉屏幕采样，避免不可见的玻璃继续抓屏。
        /// </summary>
        public double Opacity
        {
            get => _surface.Opacity;
            set
            {
                double opacity = Math.Clamp(value, 0, 1);
                if (Math.Abs(_surface.Opacity - opacity) < 0.001)
                {
                    return;
                }

                _surface.Opacity = opacity;
                if (_shadowLayer != null)
                {
                    _shadowLayer.Opacity = opacity;
                }

                if (_hairlineLayer != null)
                {
                    _hairlineLayer.Opacity = opacity;
                }

                if (_timer == null)
                {
                    return;
                }

                bool visible = opacity > 0.01
                    && _window is { IsVisible: true }
                    && _window.WindowState != WindowState.Minimized;

                if (visible)
                {
                    _timer.Start();
                }
                else
                {
                    _timer.Stop();
                }
            }
        }

        /// <summary>动态调整采样帧率。</summary>
        public void SetFrameRate(int framesPerSecond)
        {
            if (_timer == null)
            {
                return;
            }

            var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(framesPerSecond, 1, 60));
            if (Math.Abs((_timer.Interval - interval).TotalMilliseconds) > 1)
            {
                _timer.Interval = interval;
            }
        }

        #region 屏幕采样

        private void AttachScreenBackdrop()
        {
            _window = Window.GetWindow(_target);
            if (_window == null)
            {
                // 尚未挂到窗口：等加载完成后再接。
                _target.Loaded += OnTargetLoaded;
                return;
            }

            StartSampling();
        }

        private void OnTargetLoaded(object sender, RoutedEventArgs e)
        {
            _target.Loaded -= OnTargetLoaded;
            if (_disposed)
            {
                return;
            }

            _window = Window.GetWindow(_target);
            if (_window != null)
            {
                StartSampling();
            }
        }

        private void StartSampling()
        {
            if (_window == null)
            {
                return;
            }

            _window.SourceInitialized += OnWindowSourceInitialized;
            _window.IsVisibleChanged += OnWindowIsVisibleChanged;
            _window.StateChanged += OnWindowStateChanged;

            IntPtr hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd != IntPtr.Zero && _style.ExcludeFromCapture)
            {
                ApplyDisplayAffinity(hwnd);
            }

            _sampler = new ScreenSampler(Math.Clamp(_style.BackdropDownscale, 1, 24));
            _effect.Input = _sampler.Brush;

            var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(_style.FramesPerSecond, 1, 60));
            _timer = new DispatcherTimer(DispatcherPriority.Render, _target.Dispatcher) { Interval = interval };
            _timer.Tick += OnSampleTick;
            _timer.Start();
        }

        private void OnWindowSourceInitialized(object? sender, EventArgs e)
        {
            if (_window == null)
            {
                return;
            }

            IntPtr hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd != IntPtr.Zero && _style.ExcludeFromCapture)
            {
                ApplyDisplayAffinity(hwnd);
            }
        }

        /// <summary>
        /// 把宿主窗口排除出截屏范围。否则 BitBlt 会抓到玻璃窗口自身，
        /// 形成自采样反馈（画面不断放大/发白）。
        /// </summary>
        private void ApplyDisplayAffinity(IntPtr hwnd)
        {
            if (_displayAffinityApplied)
            {
                return;
            }

            _displayAffinityApplied = NativeMethods.SetWindowDisplayAffinity(
                hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);

            if (!_displayAffinityApplied)
            {
                // Win10 2004 之前无此能力：关闭采样，避免自反馈，退回玻璃片外观。
                _screenBackdropActive = false;
                _effect.Input = ShaderEffect.ImplicitInput;
                _timer?.Stop();

                // 输入已切回元素自身内容：背景几何按 1:1 重设，避免残留抓屏的偏移 / 尺寸。
                double scale = GetDpiScale();
                _effect.BackdropOffset = new Point(0, 0);
                _effect.BackdropSize = new Point(
                    Math.Max(1, _surface.ActualWidth * scale),
                    Math.Max(1, _surface.ActualHeight * scale));
            }
        }

        private void OnWindowIsVisibleChanged(object? sender, DependencyPropertyChangedEventArgs e) => UpdateTimerState();

        private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateTimerState();

        private void UpdateTimerState()
        {
            if (_timer == null || _window == null)
            {
                return;
            }

            if (_window.IsVisible && _window.WindowState != WindowState.Minimized)
            {
                _timer.Start();
            }
            else
            {
                _timer.Stop();
            }
        }

        private void OnSampleTick(object? sender, EventArgs e)
        {
            if (_disposed || _sampler == null || _surface.ActualWidth <= 0 || _surface.ActualHeight <= 0)
            {
                return;
            }

            try
            {
                var dpi = VisualTreeHelper.GetDpi(_surface);
                Point origin = _surface.PointToScreen(new Point(0, 0));

                int width = Math.Max(1, (int)Math.Round(_surface.ActualWidth * dpi.DpiScaleX));
                int height = Math.Max(1, (int)Math.Round(_surface.ActualHeight * dpi.DpiScaleY));
                int margin = Math.Max(1, (int)Math.Round(_style.CaptureMargin * dpi.DpiScaleX));

                int wantWidth = width + margin * 2;
                int wantHeight = height + margin * 2;
                EnsureCaptureCapacity(wantWidth, wantHeight);

                int captureWidth = _captureCapacityWidth;
                int captureHeight = _captureCapacityHeight;
                int padX = (captureWidth - wantWidth) / 2;
                int padY = (captureHeight - wantHeight) / 2;

                int captureX = (int)Math.Round(origin.X) - margin - padX;
                int captureY = (int)Math.Round(origin.Y) - margin - padY;

                int screenLeft = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
                int screenTop = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
                int screenRight = screenLeft + NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
                int screenBottom = screenTop + NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

                int clipLeft = Math.Max(captureX, screenLeft);
                int clipTop = Math.Max(captureY, screenTop);
                int clipRight = Math.Min(captureX + captureWidth, screenRight);
                int clipBottom = Math.Min(captureY + captureHeight, screenBottom);
                if (clipRight <= clipLeft || clipBottom <= clipTop)
                {
                    return;
                }

                // 玻璃左上角在抓屏图里的位置（也是遮罩位置），跟着裁切一起平移。
                int surfaceX = (int)Math.Round(origin.X) - clipLeft;
                int surfaceY = (int)Math.Round(origin.Y) - clipTop;

                Int32Rect mask = _style.ExcludeFromCapture
                    ? new Int32Rect(0, 0, 0, 0)
                    : new Int32Rect(surfaceX, surfaceY, width, height);
                var sampleRect = new Int32Rect(surfaceX, surfaceY, width, height);

                // 折射最大位移约 1.1×44≈48px + 模糊采样，输入纹理要留足余量。
                int viewMargin = Math.Max(4, (int)Math.Round(
                    (_effect.RimWidth * _effect.Refraction + _effect.BlurRadius * 3 + 8) * dpi.DpiScaleX));
                int viewLeft = Math.Max(0, surfaceX - viewMargin);
                int viewTop = Math.Max(0, surfaceY - viewMargin);
                int viewRight = Math.Min(clipRight - clipLeft, surfaceX + width + viewMargin);
                int viewBottom = Math.Min(clipBottom - clipTop, surfaceY + height + viewMargin);
                int viewWidth = Math.Max(1, viewRight - viewLeft);
                int viewHeight = Math.Max(1, viewBottom - viewTop);

                // 这一拍的几何快照跟着请求一起进采样器：抓回的帧会带着它一起上传，
                // 上传时再把它写进笔刷与着色器（帧与映射必须成对，不能拿当前几何去配旧帧）。
                var geometry = new BackdropFrameGeometry(
                    new Rect(viewLeft, viewTop, viewWidth, viewHeight),
                    new Point(surfaceX - viewLeft, surfaceY - viewTop),
                    new Point(viewWidth, viewHeight));

                _sampler.Request(clipLeft, clipTop, clipRight - clipLeft, clipBottom - clipTop,
                    mask, sampleRect, geometry);

                // 把工作线程已经抓好的帧（如果上一拍已完成）交给着色器。
                if (_sampler.TryUpload(out BackdropFrameGeometry frame))
                {
                    ApplyFrameGeometry(frame);
                    _screenBackdropActive = true;
                    UpdateReading();
                }
            }
            catch (InvalidOperationException)
            {
                // 元素已被移出可视化树，停止采样。
                _timer?.Stop();
            }
        }

        /// <summary>
        /// 把「上传帧自带」的几何快照写进笔刷与着色器。
        /// 帧与映射必须成对：形变时当前几何每帧都在变，而上行的帧是上一拍抓的；
        /// 混用会让新几何去索引旧帧的位图/Viewbox，越界部分采样到空白 → 整块发黑闪一下。
        /// </summary>
        private void ApplyFrameGeometry(BackdropFrameGeometry frame)
        {
            if (_sampler == null || frame.Viewbox.Width <= 0 || frame.Viewbox.Height <= 0)
            {
                return;
            }

            _sampler.Brush.ViewboxUnits = BrushMappingMode.Absolute;
            _sampler.Brush.Viewbox = frame.Viewbox;

            _effect.BackdropOffset = frame.BackdropOffset;
            _effect.BackdropSize = frame.BackdropSize;
        }

        /// <summary>
        /// 04 着色 / 06 文字着色：按背景读数更新。
        /// 墨色滞回：深墨→亮度 &lt; 0.47 切浅墨；浅墨→亮度 &gt; 0.53 切回深墨（glass.tsx read()）。
        /// </summary>
        private void UpdateReading()
        {
            if (_sampler == null)
            {
                return;
            }

            var (luminance, busyness) = _sampler.LastReading;
            bool inkIsDark = _inkIsDark;
            if (_style.AutoInk)
            {
                if (inkIsDark && luminance < LiquidGlassMaterial.InkSwitchToLightBelow)
                {
                    inkIsDark = false;
                }
                else if (!inkIsDark && luminance > LiquidGlassMaterial.InkSwitchToDarkAbove)
                {
                    inkIsDark = true;
                }
            }
            else
            {
                inkIsDark = !_style.DarkGlass;
            }

            _inkIsDark = inkIsDark;
            bool darkGlass = !inkIsDark;
            if (_darken >= 0.5)
            {
                // 染色压黑后玻璃本身已接近黑色：着色参数与墨色统一按深色玻璃处理，保证文字可读。
                darkGlass = true;
            }

            double tint = _style.AutoTint
                ? LiquidGlassMaterial.AutoTint(busyness, darkGlass)
                : _style.FixedTintAmount;

            ApplyGlassState(darkGlass, tint);
            ReadingChanged?.Invoke(new GlassReading(luminance, busyness, darkGlass, tint));
        }

        /// <summary>把视频材质参数写入着色器：浅色（白 6–22%，饱和 1.8，亮度 1.06）与深色（rgb(20,20,24) 16–38%，饱和 1.6，亮度 0.8）。</summary>
        private void ApplyGlassState(bool darkGlass, double tint)
        {
            double sat = darkGlass ? LiquidGlassMaterial.DarkSaturate : LiquidGlassMaterial.LightSaturate;
            double bri = darkGlass ? LiquidGlassMaterial.DarkBrightness : LiquidGlassMaterial.LightBrightness;
            Color tintColor = darkGlass ? LiquidGlassMaterial.TintDarkColor : LiquidGlassMaterial.TintLightColor;
            double rimA = darkGlass ? LiquidGlassMaterial.RimLightADark : LiquidGlassMaterial.RimLightALight;
            double rimB = darkGlass ? LiquidGlassMaterial.RimLightBDark : LiquidGlassMaterial.RimLightBLight;

            // 自动着色每帧随 busyness 连续变化，只有变化超过阈值才重推常量。
            if (_stateApplied && _appliedDarkGlass == darkGlass && Math.Abs(_appliedTint - tint) < 0.002)
            {
                return;
            }

            _stateApplied = true;
            _appliedDarkGlass = darkGlass;
            _appliedTint = tint;

            _effect.TintAmount = tint;
            _effect.TintColor = tintColor;
            _effect.Saturate = sat;
            _effect.Brightness = bri;
            _effect.RimLightA = rimA;
            _effect.RimLightB = rimB;
            _effect.InnerGlow = LiquidGlassMaterial.InnerGlowFactor * rimA;
            _effect.UpdateLayout(_surface.ActualWidth, _surface.ActualHeight, GetDpiScale());
        }

        /// <summary>
        /// 抓屏尺寸向上取整到 64 设备像素：胶囊形变时尺寸每帧变化，
        /// 对齐后同一段尺寸内可复用同一块 DIB / WriteableBitmap，避免逐帧重建纹理。
        /// </summary>
        private static int QuantizeCaptureSize(int size)
        {
            const int Grid = 64;
            return Math.Max(Grid, (size + Grid - 1) / Grid * Grid);
        }

        private void EnsureCaptureCapacity(int wantWidth, int wantHeight)
        {
            int width = QuantizeCaptureSize(wantWidth);
            int height = QuantizeCaptureSize(wantHeight);

            if (width <= _captureCapacityWidth && height <= _captureCapacityHeight)
            {
                return;
            }

            _captureCapacityWidth = Math.Max(_captureCapacityWidth, width);
            _captureCapacityHeight = Math.Max(_captureCapacityHeight, height);
        }

        /// <summary>形变动画期间的降载开关（分层窗口在 WPF 下走软件光栅化）。</summary>
        public void SetFastMode(bool fast)
        {
            if (_disposed)
            {
                return;
            }

            if (fast)
            {
                if (_surface.CacheMode is BitmapCache)
                {
                    return;
                }

                _surface.CacheMode = new BitmapCache
                {
                    RenderAtScale = 0.55,
                    EnableClearType = false,
                    SnapsToDevicePixels = false,
                };
            }
            else if (_surface.CacheMode != null)
            {
                _surface.CacheMode = null;
            }
        }

        #endregion

        /// <summary>非采样模式的默认玻璃本体（深色渐变）。</summary>
        private static Brush CreateStaticGlassBrush()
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

        private void OnTargetSizeChanged(object sender, SizeChangedEventArgs e) => SyncGeometry();

        private void SyncGeometry()
        {
            _effect.UpdateLayout(_surface.ActualWidth, _surface.ActualHeight, GetDpiScale());

            // 01 投影层 / 轮廓亮线层的圆角跟随胶囊形状
            var corner = new CornerRadius(Math.Max(0, _effect.CornerRadius));
            if (_shadowLayer != null)
            {
                _shadowLayer.CornerRadius = corner;
            }

            if (_hairlineLayer != null)
            {
                _hairlineLayer.CornerRadius = corner;
            }

            // 无屏幕采样时，输入就是元素自身的静态底图：按 1:1 采样。
            if (!_usesScreenBackdrop)
            {
                double scale = GetDpiScale();
                _effect.BackdropOffset = new Point(0, 0);
                _effect.BackdropSize = new Point(
                    Math.Max(1, _surface.ActualWidth * scale),
                    Math.Max(1, _surface.ActualHeight * scale));
            }
        }

        private double GetDpiScale()
        {
            try
            {
                return VisualTreeHelper.GetDpi(_surface).DpiScaleX;
            }
            catch (InvalidOperationException)
            {
                return 1.0;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            _surface.SizeChanged -= OnTargetSizeChanged;
            _target.Loaded -= OnTargetLoaded;

            if (_target is Panel panel)
            {
                if (_shadowLayer != null)
                {
                    if (_shadowParent != null)
                    {
                        _shadowParent.Children.Remove(_shadowLayer);
                    }
                    else
                    {
                        panel.Children.Remove(_shadowLayer);
                    }
                }

                if (_injectedLayer != null)
                {
                    panel.Children.Remove(_injectedLayer);
                }

                if (_hairlineLayer != null)
                {
                    panel.Children.Remove(_hairlineLayer);
                }
            }

            if (_timer != null)
            {
                _timer.Stop();
                _timer.Tick -= OnSampleTick;
                _timer = null;
            }

            if (_window != null)
            {
                _window.SourceInitialized -= OnWindowSourceInitialized;
                _window.IsVisibleChanged -= OnWindowIsVisibleChanged;
                _window.StateChanged -= OnWindowStateChanged;

                if (_displayAffinityApplied)
                {
                    IntPtr hwnd = new WindowInteropHelper(_window).Handle;
                    if (hwnd != IntPtr.Zero)
                    {
                        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_NONE);
                    }
                }
            }

            _sampler?.Dispose();
            _sampler = null;

            if (ReferenceEquals(_surface.Effect, _effect))
            {
                _surface.Effect = null;
            }
        }
    }
}
