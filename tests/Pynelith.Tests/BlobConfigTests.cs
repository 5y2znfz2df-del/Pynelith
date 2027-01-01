using Pynelith.Island.Configuration;
using Xunit;

namespace Pynelith.Tests
{
    /// <summary>融球配置项：取值范围收敛、非法点击行为回退与重置默认值。</summary>
    public sealed class BlobConfigTests
    {
        [Fact]
        public void PerformanceThreshold_IsClamped()
        {
            var config = new IslandConfig { BlobPerformanceThreshold = 10 };
            Assert.Equal(50, config.BlobPerformanceThreshold);

            config.BlobPerformanceThreshold = 200;
            Assert.Equal(100, config.BlobPerformanceThreshold);

            config.BlobPerformanceThreshold = 92;
            Assert.Equal(92, config.BlobPerformanceThreshold);
        }

        [Fact]
        public void DiameterRatio_IsClamped()
        {
            var config = new IslandConfig { BlobDiameterRatio = 0.1 };
            Assert.Equal(0.5, config.BlobDiameterRatio, 3);

            config.BlobDiameterRatio = 1.4;
            Assert.Equal(1.0, config.BlobDiameterRatio, 3);
        }

        [Fact]
        public void ClickAction_NormalizesUnknownValue()
        {
            var config = new IslandConfig { BlobClickAction = "不存在的行为" };
            Assert.Equal(BlobClickActions.PrivacySettings, config.BlobClickAction);

            config.BlobClickAction = "EXPAND";
            Assert.Equal(BlobClickActions.ExpandIsland, config.BlobClickAction);
        }

        [Fact]
        public void NotificationLists_NullBecomesEmpty()
        {
            var config = new IslandConfig
            {
                BlobNotificationApps = null!,
                BlobNotificationKeywords = null!,
            };

            Assert.Equal(string.Empty, config.BlobNotificationApps);
            Assert.Equal(string.Empty, config.BlobNotificationKeywords);
        }

        [Fact]
        public void ResetToDefaults_DisablesBlobAndRestoresSources()
        {
            var config = new IslandConfig
            {
                EnableBlobIndicator = true,
                BlobMicrophone = false,
                BlobScreenRecording = false,
                BlobPerformanceThreshold = 60,
                BlobDiameterRatio = 0.6,
                BlobClickAction = BlobClickActions.ExpandIsland,
            };

            config.ResetToDefaults();

            Assert.False(config.EnableBlobIndicator);
            Assert.True(config.BlobMicrophone);
            Assert.True(config.BlobScreenRecording);
            Assert.Equal(85, config.BlobPerformanceThreshold);
            Assert.Equal(1.0, config.BlobDiameterRatio, 3);
            Assert.Equal(BlobClickActions.PrivacySettings, config.BlobClickAction);
        }
    }
}
