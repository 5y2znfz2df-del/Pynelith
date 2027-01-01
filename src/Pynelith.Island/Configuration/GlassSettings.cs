using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Pynelith.Island.Configuration
{
    /// <summary>
    /// 玻璃材质种类（对齐 macOS 26 Liquid Glass 的 regular / clear 两种材质）。
    /// 配置里存字符串，旧配置 / 手改文件安全回退到 Regular。
    /// </summary>
    public static class GlassMaterials
    {
        /// <summary>常规：保留自适应着色，阅读对比度最高（默认）。</summary>
        public const string Regular = "Regular";

        /// <summary>清透：几乎不染色，尽量透出背后内容，仅靠折射与边缘高光成形。</summary>
        public const string Clear = "Clear";

        public static readonly (string Key, string Name)[] All =
        {
            (Regular, "常规"),
            (Clear, "清透"),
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

            return Regular;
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

            return Regular;
        }
    }

    /// <summary>
    /// 玻璃渲染性能档位（字符串存配置，便于手改 config.json）。
    /// 与 <see cref="AnimationQualityModes"/> 的动画档位分工不同：这里只决定玻璃管线本身的成本。
    /// </summary>
    public static class GlassPerformanceModes
    {
        /// <summary>自动：按显卡显存与当前动画档位选择最合适的一档。</summary>
        public const string Auto = "Auto";

        /// <summary>高性能：实时抓屏 + 边缘折射 + 色散 + Fresnel。</summary>
        public const string High = "High";

        /// <summary>均衡：实时抓屏 + 边缘折射，关闭高成本的逐通道色散。</summary>
        public const string Balanced = "Balanced";

        /// <summary>节能 / 低配：不抓屏，退回静态半透明玻璃片（亚克力观感），只有高光与边框。</summary>
        public const string Eco = "Eco";

        /// <summary>关闭：普通半透明面板，不做折射、不做模糊、不做边缘光，零抓屏开销。</summary>
        public const string Off = "Off";

        public static readonly (string Key, string Name)[] All =
        {
            (Auto, "自动"),
            (High, "高性能"),
            (Balanced, "均衡"),
            (Eco, "节能"),
            (Off, "关闭"),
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

            return Auto;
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

            return Auto;
        }
    }

    /// <summary>
    /// 液态玻璃材质参数（<see cref="IslandConfig.Glass"/>）。
    /// 全部有默认值且即时保存；旧配置里的 <see cref="IslandConfig.GlassBlurStrength"/> 会自动映射到 <see cref="Tint"/>。
    /// 默认值与视频六层材质 / @myna/liquidglass 0.3.0 完全一致，用户不调时观感与旧版相同。
    /// </summary>
    public sealed class GlassSettings : INotifyPropertyChanged
    {
        private string _material = GlassMaterials.Regular;
        private string _performanceMode = GlassPerformanceModes.Auto;
        private double _tint;
        private double _blurRadius = 2;
        private double _refraction = 1.1;
        private double _dispersion = 0.15;
        private double _edgeThickness = 44;
        private double _fresnel;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>材质：Regular（常规）/ Clear（清透）。</summary>
        public string Material
        {
            get => _material;
            set => Set(ref _material, GlassMaterials.Normalize(value));
        }

        /// <summary>性能档位：Auto / High / Balanced / Eco / Off。</summary>
        public string PerformanceMode
        {
            get => _performanceMode;
            set => Set(ref _performanceMode, GlassPerformanceModes.Normalize(value));
        }

        /// <summary>
        /// 染色程度 0..1：保持折射 / 模糊 / 边缘光，把玻璃压向黑色（1 = 最大 85% 黑）。
        /// 等价于旧配置里的 <see cref="IslandConfig.GlassBlurStrength"/>。
        /// </summary>
        public double Tint
        {
            get => _tint;
            set => Set(ref _tint, Math.Clamp(value, 0.0, 1.0));
        }

        /// <summary>背景模糊半径（DIP，默认 2 = 视频推荐值）。</summary>
        public double BlurRadius
        {
            get => _blurRadius;
            set => Set(ref _blurRadius, Math.Clamp(value, 0.0, 12.0));
        }

        /// <summary>边缘折射强度（相对边宽的偏移倍数，默认 1.1 = 视频推荐值）。</summary>
        public double Refraction
        {
            get => _refraction;
            set => Set(ref _refraction, Math.Clamp(value, 0.0, 2.0));
        }

        /// <summary>色散强度（RGB 偏移比例，默认 0.15 = ±15%）。</summary>
        public double Dispersion
        {
            get => _dispersion;
            set => Set(ref _dispersion, Math.Clamp(value, 0.0, 0.30));
        }

        /// <summary>边缘折射带宽度（DIP，默认 44 = 视频推荐值）。</summary>
        public double EdgeThickness
        {
            get => _edgeThickness;
            set => Set(ref _edgeThickness, Math.Clamp(value, 8.0, 80.0));
        }

        /// <summary>Fresnel 边缘高光强度 0..1（0 = 关闭，保持视频原版材质）。</summary>
        public double Fresnel
        {
            get => _fresnel;
            set => Set(ref _fresnel, Math.Clamp(value, 0.0, 1.0));
        }

        /// <summary>恢复默认值（逐项赋值以触发变更通知）。</summary>
        public void ResetToDefaults()
        {
            var defaults = new GlassSettings();
            CopyFrom(defaults);
        }

        /// <summary>把另一份设置逐项复制过来（导入配置 / 恢复默认共用）。</summary>
        public void CopyFrom(GlassSettings other)
        {
            if (other == null)
            {
                return;
            }

            Material = other.Material;
            PerformanceMode = other.PerformanceMode;
            Tint = other.Tint;
            BlurRadius = other.BlurRadius;
            Refraction = other.Refraction;
            Dispersion = other.Dispersion;
            EdgeThickness = other.EdgeThickness;
            Fresnel = other.Fresnel;
        }

        /// <summary>是否与默认值一致（设置页据此显示"已修改"标记）。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsDefault
        {
            get
            {
                var defaults = new GlassSettings();
                return string.Equals(_material, defaults._material, StringComparison.Ordinal)
                    && string.Equals(_performanceMode, defaults._performanceMode, StringComparison.Ordinal)
                    && Math.Abs(_tint - defaults._tint) < 1e-6
                    && Math.Abs(_blurRadius - defaults._blurRadius) < 1e-6
                    && Math.Abs(_refraction - defaults._refraction) < 1e-6
                    && Math.Abs(_dispersion - defaults._dispersion) < 1e-6
                    && Math.Abs(_edgeThickness - defaults._edgeThickness) < 1e-6
                    && Math.Abs(_fresnel - defaults._fresnel) < 1e-6;
            }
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
}
