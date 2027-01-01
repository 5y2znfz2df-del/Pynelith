using Pynelith.Island.Configuration;

namespace Pynelith.Island.Controls
{
    /// <summary>
    /// 一个玻璃性能档位对应的具体渲染参数。
    /// 与动画档位（<see cref="AnimationProfile"/>）分开：动画档管弹簧子步与帧率上限，本档管玻璃管线成本。
    /// </summary>
    public readonly struct GlassTuning
    {
        public GlassTuning(
            bool useScreenBackdrop,
            int framesPerSecond,
            double refractionScale,
            double dispersionScale,
            double blurScale,
            double fresnelScale,
            double staticSurfaceOpacity)
        {
            UseScreenBackdrop = useScreenBackdrop;
            FramesPerSecond = framesPerSecond;
            RefractionScale = refractionScale;
            DispersionScale = dispersionScale;
            BlurScale = blurScale;
            FresnelScale = fresnelScale;
            StaticSurfaceOpacity = staticSurfaceOpacity;
        }

        /// <summary>是否允许实时抓屏采样（false = 退回静态半透明玻璃片，零抓屏开销）。</summary>
        public bool UseScreenBackdrop { get; }

        /// <summary>抓屏采样帧率；0 表示不采样。</summary>
        public int FramesPerSecond { get; }

        /// <summary>折射强度倍率。</summary>
        public double RefractionScale { get; }

        /// <summary>色散强度倍率（均衡档为 0：关闭逐通道色散）。</summary>
        public double DispersionScale { get; }

        /// <summary>模糊半径倍率。</summary>
        public double BlurScale { get; }

        /// <summary>Fresnel 边缘高光倍率。</summary>
        public double FresnelScale { get; }

        /// <summary>不抓屏（静态玻璃片）时的表面不透明度。</summary>
        public double StaticSurfaceOpacity { get; }
    }

    /// <summary>
    /// 玻璃性能档位表：把配置里的 <see cref="GlassPerformanceModes"/> 解析成 <see cref="GlassTuning"/>。
    /// 默认档（Auto + 硬件 Quality）与视频六层材质的原始标定值完全一致（24fps、完整折射 / 色散），
    /// 因此不改设置的观感与 0.4.x 完全相同。
    /// </summary>
    public static class GlassProfiles
    {
        /// <summary>高性能：实时抓屏 24fps + 完整折射 / 色散 / Fresnel。</summary>
        public static readonly GlassTuning High =
            new GlassTuning(true, 24, 1.0, 1.0, 1.0, 1.0, 0.86);

        /// <summary>均衡：实时抓屏 16fps + 轻量折射（×0.85），关闭逐通道色散。</summary>
        public static readonly GlassTuning Balanced =
            new GlassTuning(true, 16, 0.85, 0.0, 1.0, 1.0, 0.86);

        /// <summary>节能 / 低配：不抓屏，静态玻璃片（亚克力观感），只剩边框高光与 Fresnel。</summary>
        public static readonly GlassTuning Eco =
            new GlassTuning(false, 0, 0.0, 0.0, 0.0, 0.5, 0.86);

        /// <summary>关闭：普通半透明面板，无折射 / 无模糊 / 无边缘光 / 零抓屏。</summary>
        public static readonly GlassTuning Off =
            new GlassTuning(false, 0, 0.0, 0.0, 0.0, 0.0, 0.72);

        /// <summary>
        /// 解析性能档位。Auto 沿用动画档位上限（由硬件显存与实时帧率降级得出）：
        /// Quality → 高性能，Balanced → 均衡，Eco → 节能。
        /// </summary>
        public static GlassTuning Resolve(string? performanceMode, AnimationProfile animationCeiling)
        {
            switch (GlassPerformanceModes.Normalize(performanceMode))
            {
                case GlassPerformanceModes.High:
                    return High;
                case GlassPerformanceModes.Balanced:
                    return Balanced;
                case GlassPerformanceModes.Eco:
                    return Eco;
                case GlassPerformanceModes.Off:
                    return Off;
                default:
                    return animationCeiling switch
                    {
                        AnimationProfile.Balanced => Balanced,
                        AnimationProfile.Eco => Eco,
                        _ => High,
                    };
            }
        }

        /// <summary>档位是否需要在设置页显示为"静态玻璃"（不抓屏）。</summary>
        public static bool IsStaticOnly(string? performanceMode, AnimationProfile animationCeiling)
            => !Resolve(performanceMode, animationCeiling).UseScreenBackdrop;
    }
}
