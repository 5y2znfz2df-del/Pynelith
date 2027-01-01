using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace Pynelith.Glass.Effects
{
    /// <summary>
    /// Siri 液态玻璃透镜 ShaderEffect —— 六层材质与 <see cref="LiquidGlassEffect"/> 一致
    /// （视频《我复刻了真正的液态玻璃！》/@myna/liquidglass 0.3.0）：
    /// 模糊 2px + 饱和/亮度、边缘折射 44px/1.1 倍/±15% 色散、自动着色、左上/右下边缘光。
    /// 形状为椭圆（正方形即正圆），并保留 Siri 中心横向色散光带与展开度动画。
    /// </summary>
    public sealed class LensGlowEffect : ShaderEffect
    {
        private static readonly PixelShader SharedShader = LoadShader();

        #region 着色器常量

        private static readonly DependencyProperty ResolutionProperty =
            DependencyProperty.Register(nameof(Resolution), typeof(Point), typeof(LensGlowEffect),
                new UIPropertyMetadata(new Point(240, 160), PixelShaderConstantCallback(0)));

        private static readonly DependencyProperty CenterProperty =
            DependencyProperty.Register(nameof(Center), typeof(Point), typeof(LensGlowEffect),
                new UIPropertyMetadata(new Point(120, 80), PixelShaderConstantCallback(1)));

        private static readonly DependencyProperty ShapeProperty =
            DependencyProperty.Register(nameof(Shape), typeof(Point4D), typeof(LensGlowEffect),
                new UIPropertyMetadata(new Point4D(44, 0, 0, 0), PixelShaderConstantCallback(2)));

        private static readonly DependencyProperty LensProperty =
            DependencyProperty.Register(nameof(Lens), typeof(Point4D), typeof(LensGlowEffect),
                new UIPropertyMetadata(
                    new Point4D(LiquidGlassMaterial.Refraction, LiquidGlassMaterial.Falloff,
                        LiquidGlassMaterial.Magnify, LiquidGlassMaterial.Dispersion),
                    PixelShaderConstantCallback(3)));

        private static readonly DependencyProperty FilterProperty =
            DependencyProperty.Register(nameof(Filter), typeof(Point4D), typeof(LensGlowEffect),
                new UIPropertyMetadata(
                    new Point4D(LiquidGlassMaterial.Blur, LiquidGlassMaterial.DarkSaturate,
                        LiquidGlassMaterial.DarkBrightness, LiquidGlassMaterial.TintDarkMin),
                    PixelShaderConstantCallback(4)));

        private static readonly DependencyProperty TintColorProperty =
            DependencyProperty.Register(nameof(TintColor), typeof(Color), typeof(LensGlowEffect),
                new UIPropertyMetadata(LiquidGlassMaterial.TintDarkColor, PixelShaderConstantCallback(5)));

        private static readonly DependencyProperty BackdropSizeProperty =
            DependencyProperty.Register(nameof(BackdropSize), typeof(Point), typeof(LensGlowEffect),
                new UIPropertyMetadata(new Point(480, 320), PixelShaderConstantCallback(6)));

        private static readonly DependencyProperty BackdropOffsetProperty =
            DependencyProperty.Register(nameof(BackdropOffset), typeof(Point), typeof(LensGlowEffect),
                new UIPropertyMetadata(new Point(120, 120), PixelShaderConstantCallback(7)));

        private static readonly DependencyProperty RimProperty =
            DependencyProperty.Register(nameof(Rim), typeof(Point4D), typeof(LensGlowEffect),
                new UIPropertyMetadata(
                    new Point4D(LiquidGlassMaterial.RimLightADark, LiquidGlassMaterial.RimLightBDark,
                        LiquidGlassMaterial.InnerGlowFactor * LiquidGlassMaterial.RimLightADark, 1.0),
                    PixelShaderConstantCallback(8)));

        private static readonly DependencyProperty BandProperty =
            DependencyProperty.Register(nameof(Band), typeof(Point4D), typeof(LensGlowEffect),
                new UIPropertyMetadata(new Point4D(0.62, 0.85, 1, 1), PixelShaderConstantCallback(9)));

        private static readonly DependencyProperty ExtraProperty =
            DependencyProperty.Register(nameof(Extra), typeof(Point4D), typeof(LensGlowEffect),
                new UIPropertyMetadata(new Point4D(1, 1, 0, 0), PixelShaderConstantCallback(10)));

        #endregion

        #region 语义化参数

        /// <summary>边缘折射带宽度（DIP），视频推荐 44px。</summary>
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

        /// <summary>背景饱和度（深色玻璃 1.6 / 浅色 1.8）。</summary>
        public double Saturate { get; set; } = LiquidGlassMaterial.DarkSaturate;

        /// <summary>背景亮度（深色玻璃 0.8 / 浅色 1.06）。</summary>
        public double Brightness { get; set; } = LiquidGlassMaterial.DarkBrightness;

        /// <summary>着色透明度 0..1（深色 0.16–0.38 / 浅色 0.06–0.22，按 busyness 自动）。</summary>
        public double TintAmount { get; set; } = LiquidGlassMaterial.TintDarkMin;

        /// <summary>着色颜色：深色 rgb(20 20 24) / 浅色白。</summary>
        public Color TintColor { get; set; } = LiquidGlassMaterial.TintDarkColor;

        /// <summary>左上边缘光亮线透明度。</summary>
        public double RimLightA { get; set; } = LiquidGlassMaterial.RimLightADark;

        /// <summary>右下边缘光亮线透明度。</summary>
        public double RimLightB { get; set; } = LiquidGlassMaterial.RimLightBDark;

        /// <summary>左上内发光透明度。</summary>
        public double InnerGlow { get; set; } = LiquidGlassMaterial.InnerGlowFactor * LiquidGlassMaterial.RimLightADark;

        /// <summary>表面整体不透明度 0..1。</summary>
        public double SurfaceOpacity { get; set; } = 1.0;

        /// <summary>内部染色权重 0..1：1 = 内部只输出染色 + 自发光，真实桌面由窗口透出（录屏兼容模式）。</summary>
        public double InteriorTintWeight { get; set; }

        /// <summary>透镜展开度 0..1：0 = 完全透明（尚未展开），1 = 完全显示。</summary>
        public double Reveal { get; set; } = 1;

        /// <summary>光带总强度 0..1（由状态驱动：脉动 / 流动 / 呼吸 / 收拢）。</summary>
        public double BandIntensity { get; set; } = 0.6;

        /// <summary>光带收拢度 0..1：1 = 完全收拢到中心并变暗（关闭动画）。</summary>
        public double BandCollapse { get; set; }

        /// <summary>光带半宽 0..1（相对椭圆半宽）。1 = 横贯整个椭圆。</summary>
        public double BandHalfWidth { get; set; } = 1.0;

        /// <summary>光带核心亮度 0..1：越大中心越白。</summary>
        public double BandCoreBrightness { get; set; } = 0.85;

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
            RegisterPixelShaderSamplerProperty("Input", typeof(LensGlowEffect), 0);

        #endregion

        private Point Resolution { get => (Point)GetValue(ResolutionProperty); set => SetValue(ResolutionProperty, value); }
        private Point Center { get => (Point)GetValue(CenterProperty); set => SetValue(CenterProperty, value); }
        private Point4D Shape { get => (Point4D)GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }
        private Point4D Lens { get => (Point4D)GetValue(LensProperty); set => SetValue(LensProperty, value); }
        private Point4D Filter { get => (Point4D)GetValue(FilterProperty); set => SetValue(FilterProperty, value); }
        private Color TintColorValue { get => (Color)GetValue(TintColorProperty); set => SetValue(TintColorProperty, value); }
        private Point4D Rim { get => (Point4D)GetValue(RimProperty); set => SetValue(RimProperty, value); }
        private Point4D Band { get => (Point4D)GetValue(BandProperty); set => SetValue(BandProperty, value); }
        private Point4D Extra { get => (Point4D)GetValue(ExtraProperty); set => SetValue(ExtraProperty, value); }

        public LensGlowEffect()
        {
            PixelShader = SharedShader;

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
            UpdateShaderValue(BandProperty);
            UpdateShaderValue(ExtraProperty);

            PushUniforms(240, 160, 1.0);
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
            Shape = new Point4D(Math.Max(RimWidth, 0) * scale, 0, 0, 0);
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
                Math.Clamp(SurfaceOpacity, 0, 1));
            Band = new Point4D(
                Math.Clamp(BandHalfWidth, 0.01, 1),
                Math.Clamp(BandCoreBrightness, 0, 1),
                Math.Clamp(BandIntensity, 0, 1),
                Math.Clamp(BandCollapse, 0, 1));
            Extra = new Point4D(
                scale,
                Math.Clamp(Reveal, 0, 1),
                Math.Clamp(InteriorTintWeight, 0, 1),
                0);
        }

        private static PixelShader LoadShader()
        {
            return new PixelShader
            {
                UriSource = new Uri(
                    "pack://application:,,,/Pynelith.Glass;component/Effects/Assets/LensGlow.gshader",
                    UriKind.Absolute),
            };
        }
    }
}
