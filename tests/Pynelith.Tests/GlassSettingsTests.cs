using System.Text.Json;
using Pynelith.Island.Configuration;
using Pynelith.Island.Controls;
using Xunit;

namespace Pynelith.Tests
{
    /// <summary>液态玻璃材质配置：默认值、旧字段迁移、性能档位与材质合成。</summary>
    public sealed class GlassSettingsTests
    {
        [Fact]
        public void Defaults_MatchVideoMaterialCalibration()
        {
            var glass = new GlassSettings();

            Assert.Equal(GlassMaterials.Regular, glass.Material);
            Assert.Equal(GlassPerformanceModes.Auto, glass.PerformanceMode);
            Assert.Equal(0.0, glass.Tint, 3);
            Assert.Equal(2.0, glass.BlurRadius, 3);
            Assert.Equal(1.1, glass.Refraction, 3);
            Assert.Equal(0.15, glass.Dispersion, 3);
            Assert.Equal(44.0, glass.EdgeThickness, 3);
            Assert.Equal(0.0, glass.Fresnel, 3);
            Assert.True(glass.IsDefault);
        }

        [Fact]
        public void Values_AreClampedAndNormalized()
        {
            var glass = new GlassSettings
            {
                Tint = 5,
                BlurRadius = -3,
                Refraction = 99,
                Dispersion = 9,
                EdgeThickness = 1,
                Fresnel = 2,
                Material = "莫名其妙",
                PerformanceMode = "Zzz",
            };

            Assert.Equal(1.0, glass.Tint, 3);
            Assert.Equal(0.0, glass.BlurRadius, 3);
            Assert.Equal(2.0, glass.Refraction, 3);
            Assert.Equal(0.30, glass.Dispersion, 3);
            Assert.Equal(8.0, glass.EdgeThickness, 3);
            Assert.Equal(1.0, glass.Fresnel, 3);
            Assert.Equal(GlassMaterials.Regular, glass.Material);
            Assert.Equal(GlassPerformanceModes.Auto, glass.PerformanceMode);
        }

        [Fact]
        public void LegacyGlassBlurStrength_MapsToGlassTint()
        {
            var config = new IslandConfig { GlassBlurStrength = 0.4 };

            Assert.Equal(0.4, config.Glass.Tint, 3);
            Assert.Equal(0.4, config.GlassBlurStrength, 3);

            config.Glass.Tint = 0.7;
            Assert.Equal(0.7, config.GlassBlurStrength, 3);
        }

        [Fact]
        public void LegacyConfigJson_MigratesIntoGlassSettings()
        {
            // 0.4.x 的 config.json：只有 GlassBlurStrength，没有 Glass 段
            string json = "{\"GlassBlurStrength\":0.55}";
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var config = JsonSerializer.Deserialize<IslandConfig>(json, options);

            Assert.NotNull(config);
            Assert.Equal(0.55, config!.Glass.Tint, 3);
            Assert.Equal(2.0, config.Glass.BlurRadius, 3);
        }

        [Fact]
        public void JsonRoundTrip_KeepsGlassSettings()
        {
            var config = new IslandConfig();
            config.Glass.Tint = 0.3;
            config.Glass.Refraction = 1.4;
            config.Glass.PerformanceMode = GlassPerformanceModes.Balanced;
            config.Glass.Material = GlassMaterials.Clear;

            string json = JsonSerializer.Serialize(config);
            var back = JsonSerializer.Deserialize<IslandConfig>(json);

            Assert.NotNull(back);
            Assert.Equal(0.3, back!.Glass.Tint, 3);
            Assert.Equal(1.4, back.Glass.Refraction, 3);
            Assert.Equal(GlassPerformanceModes.Balanced, back.Glass.PerformanceMode);
            Assert.Equal(GlassMaterials.Clear, back.Glass.Material);
            Assert.DoesNotContain("IsDefault", json);
        }

        [Fact]
        public void PerformanceProfiles_AutoFollowsAnimationCeiling()
        {
            Assert.Equal(GlassProfiles.High, GlassProfiles.Resolve(GlassPerformanceModes.Auto, AnimationProfile.Quality));
            Assert.Equal(GlassProfiles.Balanced, GlassProfiles.Resolve(GlassPerformanceModes.Auto, AnimationProfile.Balanced));
            Assert.Equal(GlassProfiles.Eco, GlassProfiles.Resolve(GlassPerformanceModes.Auto, AnimationProfile.Eco));

            // 默认档与旧版行为完全一致：抓屏 24fps + 完整折射/色散
            Assert.True(GlassProfiles.High.UseScreenBackdrop);
            Assert.Equal(24, GlassProfiles.High.FramesPerSecond);
            Assert.Equal(1.0, GlassProfiles.High.DispersionScale, 3);

            // 均衡关闭色散；节能/关闭不抓屏
            Assert.True(GlassProfiles.Balanced.UseScreenBackdrop);
            Assert.Equal(0.0, GlassProfiles.Balanced.DispersionScale, 3);
            Assert.False(GlassProfiles.Eco.UseScreenBackdrop);
            Assert.False(GlassProfiles.Off.UseScreenBackdrop);
            Assert.Equal(0.0, GlassProfiles.Off.RefractionScale, 3);
        }

        [Fact]
        public void ClearMaterial_ReducesTintAndBlur()
        {
            var settings = new GlassSettings { Tint = 0.6, BlurRadius = 2 };

            GlassMaterialSpec regular = GlassHost.Resolve(null, settings, AnimationProfile.Quality);
            settings.Material = GlassMaterials.Clear;
            GlassMaterialSpec clear = GlassHost.Resolve(null, settings, AnimationProfile.Quality);

            Assert.Equal(0.6, regular.EffectiveTint, 3);
            Assert.Equal(0.6 * 0.35, clear.EffectiveTint, 3);
            Assert.True(clear.BlurRadius < regular.BlurRadius);
        }

        [Fact]
        public void BalancedProfile_ZeroesDispersion()
        {
            var settings = new GlassSettings
            {
                PerformanceMode = GlassPerformanceModes.Balanced,
                Dispersion = 0.15,
                Refraction = 1.1,
            };

            GlassMaterialSpec spec = GlassHost.Resolve(null, settings, AnimationProfile.Quality);

            Assert.Equal(0.0, spec.Dispersion, 3);
            Assert.Equal(1.1 * 0.85, spec.Refraction, 3);
            Assert.Equal(16, spec.Tuning.FramesPerSecond);
        }

        [Fact]
        public void CopyFrom_CopiesEverySetting()
        {
            var source = new IslandConfig();
            source.Theme = ThemeStyles.PureBlack;
            source.CornerRadius = 30;
            source.Glass.Tint = 0.5;
            source.Glass.Fresnel = 0.4;

            var target = new IslandConfig();
            target.CopyFrom(source);

            Assert.Equal(ThemeStyles.PureBlack, target.Theme);
            Assert.Equal(30, target.CornerRadius, 3);
            Assert.Equal(0.5, target.Glass.Tint, 3);
            Assert.Equal(0.4, target.Glass.Fresnel, 3);
            // 保留嵌套实例引用，订阅者不断线
            GlassSettings nested = target.Glass;
            target.CopyFrom(source);
            Assert.Same(nested, target.Glass);
        }
    }
}
