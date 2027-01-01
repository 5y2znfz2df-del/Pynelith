using System;
using System.Windows;
using Pynelith.Island.Configuration;

namespace Pynelith.Island.Controls
{
    /// <summary>
    /// 解析后的玻璃材质参数：配置（<see cref="GlassSettings"/>）+ 元素附加属性覆盖 + 性能档位合成，
    /// 由宿主（灵动岛 / 菜单 / 弹窗 / 设置窗口）落到 <c>LiquidGlassSurface.LiquidGlassStyle</c>。
    /// </summary>
    public readonly struct GlassMaterialSpec
    {
        public GlassMaterialSpec(
            string material,
            GlassTuning tuning,
            bool isEnabled,
            bool isInteractive,
            double tint,
            double tintScale,
            double blurRadius,
            double refraction,
            double dispersion,
            double edgeThickness,
            double fresnel,
            double staticSurfaceOpacity)
        {
            Material = material;
            Tuning = tuning;
            IsEnabled = isEnabled;
            IsInteractive = isInteractive;
            Tint = tint;
            TintScale = tintScale;
            BlurRadius = blurRadius;
            Refraction = refraction;
            Dispersion = dispersion;
            EdgeThickness = edgeThickness;
            Fresnel = fresnel;
            StaticSurfaceOpacity = staticSurfaceOpacity;
        }

        /// <summary>材质种类：Regular / Clear。</summary>
        public string Material { get; }

        /// <summary>生效的性能档位参数（抓屏开关 / 帧率 / 各倍率）。</summary>
        public GlassTuning Tuning { get; }

        /// <summary>总开关：false 时宿主应直接使用普通半透明面板，不装玻璃层。</summary>
        public bool IsEnabled { get; }

        /// <summary>是否响应悬停 / 按压反馈（触摸板与键鼠辅助场景可关）。</summary>
        public bool IsInteractive { get; }

        /// <summary>染色程度 0..1（未乘材质系数）。</summary>
        public double Tint { get; }

        /// <summary>材质染色系数：Regular 1.0 / Clear 0.35。</summary>
        public double TintScale { get; }

        /// <summary>生效的染色程度（已乘材质系数与性能档位）。</summary>
        public double EffectiveTint => Math.Clamp(Tint * TintScale, 0.0, 1.0);

        /// <summary>背景模糊半径（DIP，已乘档位与材质系数）。</summary>
        public double BlurRadius { get; }

        /// <summary>边缘折射强度（已乘性能档位）。</summary>
        public double Refraction { get; }

        /// <summary>色散强度（已乘性能档位）。</summary>
        public double Dispersion { get; }

        /// <summary>边缘折射带宽度（DIP）。</summary>
        public double EdgeThickness { get; }

        /// <summary>Fresnel 边缘高光强度 0..1（已乘性能档位）。</summary>
        public double Fresnel { get; }

        /// <summary>不抓屏（静态玻璃片）时的表面不透明度。</summary>
        public double StaticSurfaceOpacity { get; }
    }

    /// <summary>
    /// 可复用玻璃宿主的附加属性（<c>GlassHost.IsGlassEnabled="True"</c> 等）。
    /// 附加属性只是"就地覆盖"：没设置的项会回落到 <see cref="GlassSettings"/> 里的全局配置，
    /// 因此页面不需要重复写任何参数就能获得一致的材质。
    /// 约定：double 附加属性默认 <see cref="double.NaN"/> 表示"未设置"，string 默认 null 表示"未设置"。
    /// </summary>
    public static class GlassHost
    {
        public static readonly DependencyProperty IsGlassEnabledProperty = DependencyProperty.RegisterAttached(
            "IsGlassEnabled", typeof(bool), typeof(GlassHost), new FrameworkPropertyMetadata(true));

        public static readonly DependencyProperty MaterialProperty = DependencyProperty.RegisterAttached(
            "Material", typeof(string), typeof(GlassHost), new FrameworkPropertyMetadata(null));

        public static readonly DependencyProperty PerformanceModeProperty = DependencyProperty.RegisterAttached(
            "PerformanceMode", typeof(string), typeof(GlassHost), new FrameworkPropertyMetadata(null));

        public static readonly DependencyProperty BlurRadiusProperty = DependencyProperty.RegisterAttached(
            "BlurRadius", typeof(double), typeof(GlassHost), new FrameworkPropertyMetadata(double.NaN));

        public static readonly DependencyProperty RefractionStrengthProperty = DependencyProperty.RegisterAttached(
            "RefractionStrength", typeof(double), typeof(GlassHost), new FrameworkPropertyMetadata(double.NaN));

        public static readonly DependencyProperty DispersionStrengthProperty = DependencyProperty.RegisterAttached(
            "DispersionStrength", typeof(double), typeof(GlassHost), new FrameworkPropertyMetadata(double.NaN));

        public static readonly DependencyProperty EdgeThicknessProperty = DependencyProperty.RegisterAttached(
            "EdgeThickness", typeof(double), typeof(GlassHost), new FrameworkPropertyMetadata(double.NaN));

        public static readonly DependencyProperty FresnelStrengthProperty = DependencyProperty.RegisterAttached(
            "FresnelStrength", typeof(double), typeof(GlassHost), new FrameworkPropertyMetadata(double.NaN));

        public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
            "CornerRadius", typeof(double), typeof(GlassHost), new FrameworkPropertyMetadata(double.NaN));

        public static readonly DependencyProperty IsInteractiveProperty = DependencyProperty.RegisterAttached(
            "IsInteractive", typeof(bool), typeof(GlassHost), new FrameworkPropertyMetadata(true));

        public static string? GetMaterial(DependencyObject element) => (string?)element.GetValue(MaterialProperty);
        public static void SetMaterial(DependencyObject element, string? value) => element.SetValue(MaterialProperty, value);

        public static string? GetPerformanceMode(DependencyObject element) => (string?)element.GetValue(PerformanceModeProperty);
        public static void SetPerformanceMode(DependencyObject element, string? value) => element.SetValue(PerformanceModeProperty, value);

        public static double GetBlurRadius(DependencyObject element) => (double)element.GetValue(BlurRadiusProperty);
        public static void SetBlurRadius(DependencyObject element, double value) => element.SetValue(BlurRadiusProperty, value);

        public static double GetRefractionStrength(DependencyObject element) => (double)element.GetValue(RefractionStrengthProperty);
        public static void SetRefractionStrength(DependencyObject element, double value) => element.SetValue(RefractionStrengthProperty, value);

        public static double GetDispersionStrength(DependencyObject element) => (double)element.GetValue(DispersionStrengthProperty);
        public static void SetDispersionStrength(DependencyObject element, double value) => element.SetValue(DispersionStrengthProperty, value);

        public static double GetEdgeThickness(DependencyObject element) => (double)element.GetValue(EdgeThicknessProperty);
        public static void SetEdgeThickness(DependencyObject element, double value) => element.SetValue(EdgeThicknessProperty, value);

        public static double GetFresnelStrength(DependencyObject element) => (double)element.GetValue(FresnelStrengthProperty);
        public static void SetFresnelStrength(DependencyObject element, double value) => element.SetValue(FresnelStrengthProperty, value);

        public static double GetCornerRadius(DependencyObject element) => (double)element.GetValue(CornerRadiusProperty);
        public static void SetCornerRadius(DependencyObject element, double value) => element.SetValue(CornerRadiusProperty, value);

        public static bool GetIsInteractive(DependencyObject element) => (bool)element.GetValue(IsInteractiveProperty);
        public static void SetIsInteractive(DependencyObject element, bool value) => element.SetValue(IsInteractiveProperty, value);

        /// <summary>
        /// 解析元素上的圆角覆盖值；未设置（NaN）时返回 null，由宿主回落到配置里的圆角。
        /// </summary>
        public static double? ResolveCornerRadius(FrameworkElement? element)
        {
            if (element == null)
            {
                return null;
            }

            double value = GetCornerRadius(element);
            return double.IsNaN(value) || value <= 0 ? null : value;
        }

        /// <summary>
        /// 把全局配置 + 元素附加属性 + 性能档位合成为一份完整的玻璃材质参数。
        /// </summary>
        /// <param name="element">宿主元素（可为 null：只用全局配置）。</param>
        /// <param name="settings">配置里的 <see cref="IslandConfig.Glass"/>。</param>
        /// <param name="animationCeiling">动画档位上限（Auto 性能档据此选择）。</param>
        public static GlassMaterialSpec Resolve(
            FrameworkElement? element,
            GlassSettings settings,
            AnimationProfile animationCeiling)
        {
            settings ??= new GlassSettings();

            string material = GlassMaterials.Normalize(
                ReadString(element, MaterialProperty) ?? settings.Material);
            string mode = ReadString(element, PerformanceModeProperty) ?? settings.PerformanceMode;
            GlassTuning tuning = GlassProfiles.Resolve(mode, animationCeiling);

            bool isEnabled = element == null || GetIsGlassEnabled(element);
            bool isInteractive = element == null || GetIsInteractive(element);

            double tint = Math.Clamp(settings.Tint, 0.0, 1.0);
            double blur = FirstValid(ReadDouble(element, BlurRadiusProperty), settings.BlurRadius);
            double refraction = FirstValid(ReadDouble(element, RefractionStrengthProperty), settings.Refraction);
            double dispersion = FirstValid(ReadDouble(element, DispersionStrengthProperty), settings.Dispersion);
            double edge = FirstValid(ReadDouble(element, EdgeThicknessProperty), settings.EdgeThickness);
            double fresnel = FirstValid(ReadDouble(element, FresnelStrengthProperty), settings.Fresnel);

            // macOS 26 的两种材质差异：Clear 几乎不染色、模糊更轻，主要靠折射与边缘高光成形。
            bool clear = string.Equals(material, GlassMaterials.Clear, StringComparison.Ordinal);
            double tintScale = clear ? 0.35 : 1.0;
            double blurScale = clear ? 0.6 : 1.0;

            return new GlassMaterialSpec(
                material: material,
                tuning: tuning,
                isEnabled: isEnabled,
                isInteractive: isInteractive,
                tint: tint,
                tintScale: tintScale,
                blurRadius: Math.Clamp(blur, 0.0, 12.0) * tuning.BlurScale * blurScale,
                refraction: Math.Clamp(refraction, 0.0, 2.0) * tuning.RefractionScale,
                dispersion: Math.Clamp(dispersion, 0.0, 0.30) * tuning.DispersionScale,
                edgeThickness: Math.Clamp(edge, 8.0, 80.0),
                fresnel: Math.Clamp(fresnel, 0.0, 1.0) * tuning.FresnelScale,
                staticSurfaceOpacity: tuning.StaticSurfaceOpacity);
        }

        /// <summary>解析性能档位（附加属性优先，其次全局配置，Auto 按动画档位上限落档）。</summary>
        public static GlassTuning ResolveTuning(
            FrameworkElement? element,
            GlassSettings settings,
            AnimationProfile animationCeiling)
        {
            settings ??= new GlassSettings();
            string mode = ReadString(element, PerformanceModeProperty) ?? settings.PerformanceMode;
            return GlassProfiles.Resolve(mode, animationCeiling);
        }

        public static bool GetIsGlassEnabled(DependencyObject element) => (bool)element.GetValue(IsGlassEnabledProperty);
        public static void SetIsGlassEnabled(DependencyObject element, bool value) => element.SetValue(IsGlassEnabledProperty, value);

        private static string? ReadString(FrameworkElement? element, DependencyProperty property)
        {
            if (element == null)
            {
                return null;
            }

            string? value = element.GetValue(property) as string;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static double ReadDouble(FrameworkElement? element, DependencyProperty property)
        {
            if (element == null)
            {
                return double.NaN;
            }

            return (double)element.GetValue(property);
        }

        private static double FirstValid(double overrideValue, double fallback)
            => double.IsNaN(overrideValue) ? fallback : overrideValue;
    }
}
