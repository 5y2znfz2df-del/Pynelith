using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace Pynelith.Glass.Effects
{
    /// <summary>
    /// 液态玻璃 ShaderEffect —— 六层材质（投影由 WPF 层负责，其余五层在 LiquidGlass.fx）。
    /// 默认参数逐项对应视频《我复刻了真正的液态玻璃！》/@myna/liquidglass：
    /// 浅色着色白 6%–22%、模糊 2px、饱和度 180%、亮度 1.06；
    /// 深色着色 rgb(20 20 24) 16%–38%、饱和度 160%、亮度 0.8；
    /// 折射边宽 44px、边缘偏移 1.1 倍边宽、色散 ±15%。
    /// </summary>
    public sealed class LiquidGlassEffect : ShaderEffect
    {
        private static readonly PixelShader SharedShader = LoadShader();

        #region 着色器常量

        private static readonly DependencyProperty ResolutionProperty =
            DependencyProperty.Register(nameof(Resolution), typeof(Point), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point(428, 248), PixelShaderConstantCallback(0)));

        private static readonly DependencyProperty CenterProperty =
            DependencyProperty.Register(nameof(Center), typeof(Point), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point(214, 124), PixelShaderConstantCallback(1)));

        private static readonly DependencyProperty ShapeProperty =
            DependencyProperty.Register(nameof(Shape), typeof(Point4D), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point4D(46, 44, 0, 0), PixelShaderConstantCallback(2)));

        private static readonly DependencyProperty LensProperty =
            DependencyProperty.Register(nameof(Lens), typeof(Point4D), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(
                    new Point4D(LiquidGlassMaterial.Refraction, LiquidGlassMaterial.Falloff,
                        LiquidGlassMaterial.Magnify, LiquidGlassMaterial.Dispersion),
                    PixelShaderConstantCallback(3)));

        private static readonly DependencyProperty FilterProperty =
            DependencyProperty.Register(nameof(Filter), typeof(Point4D), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(
                    new Point4D(LiquidGlassMaterial.Blur, LiquidGlassMaterial.LightSaturate,
                        LiquidGlassMaterial.LightBrightness, LiquidGlassMaterial.TintLightMin),
                    PixelShaderConstantCallback(4)));

        private static readonly DependencyProperty TintColorProperty =
            DependencyProperty.Register(nameof(TintColor), typeof(Color), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(LiquidGlassMaterial.TintLightColor, PixelShaderConstantCallback(5)));

        private static readonly DependencyProperty BackdropSizeProperty =
            DependencyProperty.Register(nameof(BackdropSize), typeof(Point), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point(668, 488), PixelShaderConstantCallback(6)));

        private static readonly DependencyProperty BackdropOffsetProperty =
            DependencyProperty.Register(nameof(BackdropOffset), typeof(Point), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point(120, 120), PixelShaderConstantCallback(7)));

        private static readonly DependencyProperty RimProperty =
            DependencyProperty.Register(nameof(Rim), typeof(Point4D), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(
                    new Point4D(LiquidGlassMaterial.RimLightALight, LiquidGlassMaterial.RimLightBLight,
                        LiquidGlassMaterial.InnerGlowFactor * LiquidGlassMaterial.RimLightALight, 0),
                    PixelShaderConstantCallback(8)));

        private static readonly DependencyProperty ExtraProperty =
            DependencyProperty.Register(nameof(Extra), typeof(Point4D), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point4D(1, 1, 0, 0), PixelShaderConstantCallback(9)));

        private static readonly DependencyProperty DarkenProperty =
            DependencyProperty.Register(nameof(Darken), typeof(Point4D), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point4D(0, 0, 0, 0), PixelShaderConstantCallback(10)));

        private static readonly DependencyProperty EdgeProperty =
            DependencyProperty.Register(nameof(Edge), typeof(Point4D), typeof(LiquidGlassEffect),
                new UIPropertyMetadata(new Point4D(0, 0, 0, 0), PixelShaderConstantCallback(11)));

        #endregion

        #region 语义化参数（由 LiquidGlassSurface 在同步几何时推入）

        /// <summary>圆角半径（DIP）。</summary>
        public double CornerRadius { get; set; } = 46;

        /// <summary>边缘折射带宽度（DIP），视频推荐 44px（超出短边一半时按半短边截断）。</summary>
        public double RimWidth { get; set; } = LiquidGlassMaterial.Rim;

        /// <summary>边缘偏移倍数（相对边宽），视频推荐 1.1。</summary>
        public double Refraction { get; set; } = LiquidGlassMaterial.Refraction;

        /// <summary>折射衰减指数。</summary>
        public double Falloff { get; set; } = LiquidGlassMaterial.Falloff;

        /// <summary>中心放大比例。</summary>
        public double Magnify { get; set; } = LiquidGlassMaterial.Magnify;

        /// <summary>RGB 色散 ±15%。</summary>
        public double Dispersion { get; set; } = LiquidGlassMaterial.Dispersion;

        /// <summary>背景模糊半径（DIP），视频推荐 2px。</summary>
        public double BlurRadius { get; set; } = LiquidGlassMaterial.Blur;

        /// <summary>背景饱和度：浅色 1.8 / 深色 1.6。</summary>
        public double Saturate { get; set; } = LiquidGlassMaterial.LightSaturate;

        /// <summary>背景亮度：浅色 1.06 / 深色 0.8。</summary>
        public double Brightness { get; set; } = LiquidGlassMaterial.LightBrightness;

        /// <summary>着色透明度 0..1（浅色 0.06–0.22 / 深色 0.16–0.38，由 busyness 自动给出）。</summary>
        public double TintAmount { get; set; } = LiquidGlassMaterial.TintLightMin;

        /// <summary>着色颜色：浅色白 / 深色 rgb(20 20 24)。</summary>
        public Color TintColor { get; set; } = LiquidGlassMaterial.TintLightColor;

        /// <summary>左上边缘光亮线透明度（浅色 1 / 深色 0.8）。</summary>
        public double RimLightA { get; set; } = LiquidGlassMaterial.RimLightALight;

        /// <summary>右下边缘光亮线透明度（浅色 0.55 / 深色 0.32）。</summary>
        public double RimLightB { get; set; } = LiquidGlassMaterial.RimLightBLight;

        /// <summary>左上内发光透明度（= 0.3 × RimLightA）。</summary>
        public double InnerGlow { get; set; } = LiquidGlassMaterial.InnerGlowFactor * LiquidGlassMaterial.RimLightALight;

        /// <summary>表面整体不透明度 0..1（常规 1；兼容/免抓屏主题可略低让桌面透出）。</summary>
        public double SurfaceOpacity { get; set; } = 1.0;

        /// <summary>
        /// 染色程度叠加的黑色比例 0..0.85：在保留折射、模糊、内发光、边缘亮线的前提下把玻璃压黑。
        /// 由宿主的「染色程度」滑杆映射：0 = 不染色，1 = 最大 85% 黑。
        /// </summary>
        public double Darken { get; set; }

        /// <summary>
        /// 边缘 Fresnel 高光强度 0..1：越贴近轮廓越亮、迎光侧（左上）更强。默认 0（关闭，保持视频原版材质）。
        /// </summary>
        public double Fresnel { get; set; }

        /// <summary>抓屏图像尺寸（物理像素）。</summary>
        public Point BackdropSize
        {
            get => (Point)GetValue(BackdropSizeProperty);
            set => SetValue(BackdropSizeProperty, value);
        }

        /// <summary>元素原点在抓屏图像中的偏移（物理像素）。</summary>
        public Point BackdropOffset
        {
            get => (Point)GetValue(BackdropOffsetProperty);
            set => SetValue(BackdropOffsetProperty, value);
        }

        /// <summary>抓屏背景（ImageBrush）。</summary>
        public Brush Input
        {
            get => (Brush)GetValue(InputProperty);
            set => SetValue(InputProperty, value);
        }

        public static readonly DependencyProperty InputProperty =
            RegisterPixelShaderSamplerProperty("Input", typeof(LiquidGlassEffect), 0);

        #endregion

        private Point Resolution { get => (Point)GetValue(ResolutionProperty); set => SetValue(ResolutionProperty, value); }
        private Point Center { get => (Point)GetValue(CenterProperty); set => SetValue(CenterProperty, value); }
        private Point4D Shape { get => (Point4D)GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }
        private Point4D Lens { get => (Point4D)GetValue(LensProperty); set => SetValue(LensProperty, value); }
        private Point4D Filter { get => (Point4D)GetValue(FilterProperty); set => SetValue(FilterProperty, value); }
        private Color TintColorValue { get => (Color)GetValue(TintColorProperty); set => SetValue(TintColorProperty, value); }
        private Point4D Rim { get => (Point4D)GetValue(RimProperty); set => SetValue(RimProperty, value); }
        private Point4D Extra { get => (Point4D)GetValue(ExtraProperty); set => SetValue(ExtraProperty, value); }
        private Point4D DarkenValue { get => (Point4D)GetValue(DarkenProperty); set => SetValue(DarkenProperty, value); }
        private Point4D Edge { get => (Point4D)GetValue(EdgeProperty); set => SetValue(EdgeProperty, value); }

        public LiquidGlassEffect()
        {
            PixelShader = SharedShader;

            // 常量 DP 的默认值不会自动送入着色器，必须显式初始化。
            UpdateShaderValue(InputProperty);
            UpdateShaderValue(ResolutionProperty);
            UpdateShaderValue(CenterProperty);
            UpdateShaderValue(ShapeProperty);
            UpdateShaderValue(LensProperty);
            UpdateShaderValue(FilterProperty);
            UpdateShaderValue(TintColorProperty);
            UpdateShaderValue(BackdropSizeProperty);
            UpdateShaderValue(BackdropOffsetProperty);
            UpdateShaderValue(RimProperty);
            UpdateShaderValue(ExtraProperty);
            UpdateShaderValue(DarkenProperty);
            UpdateShaderValue(EdgeProperty);

            PushUniforms(428, 248, 1.0);
        }

        /// <summary>按元素尺寸与 DPI 重算着色器常量（长度按 DPI 缩放）。</summary>
        public void UpdateLayout(double width, double height, double dpiScale)
        {
            PushUniforms(width, height, dpiScale <= 0 ? 1.0 : dpiScale);
        }

        private void PushUniforms(double width, double height, double scale)
        {
            double w = Math.Max(width, 1) * scale;
            double h = Math.Max(height, 1) * scale;

            Resolution = new Point(w, h);
            Center = new Point(w * 0.5, h * 0.5);
            Shape = new Point4D(CornerRadius * scale, RimWidth * scale, 0, 0);
            Lens = new Point4D(
                Math.Max(Refraction, 0),
                Math.Max(Falloff, 0.001),
                Math.Max(Magnify, 0),
                Math.Clamp(Dispersion, 0, 1));
            Filter = new Point4D(
                Math.Max(BlurRadius, 0) * scale,
                Math.Max(Saturate, 0),
                Math.Max(Brightness, 0),
                Math.Clamp(TintAmount, 0, 1));
            TintColorValue = TintColor;
            Rim = new Point4D(
                Math.Clamp(RimLightA, 0, 1),
                Math.Clamp(RimLightB, 0, 1),
                Math.Clamp(InnerGlow, 0, 1),
                0);
            Extra = new Point4D(scale, Math.Clamp(SurfaceOpacity, 0, 1), 0, 0);
            DarkenValue = new Point4D(
                Math.Clamp(Darken, 0, LiquidGlassMaterial.DarkenMax), 0, 0, 0);
            Edge = new Point4D(Math.Clamp(Fresnel, 0, 1), 0, 0, 0);
        }

        private static PixelShader LoadShader()
        {
            return new PixelShader
            {
                UriSource = new Uri(
                    "pack://application:,,,/Pynelith.Glass;component/Effects/Assets/LiquidGlass.gshader",
                    UriKind.Absolute),
            };
        }
    }
}
