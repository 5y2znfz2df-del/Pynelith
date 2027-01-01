using System.Collections.Generic;
using System.Text.Json;
using Pynelith.Island.Services.Motion;
using Xunit;

namespace Pynelith.Tests
{
    /// <summary>形变导出：没有融球时保持旧版单图层，有融球时追加椭圆副图层。</summary>
    public sealed class MotionTraceTests
    {
        private static MotionFrame Capsule(double time)
            => new MotionFrame(time, 10, 0, 100, 30, 15);

        private static MotionFrame CapsuleWithBlob(double time, double radius)
            => new MotionFrame(time, 10, 0, 100, 30, 15, true, 160, 20, radius);

        [Fact]
        public void MotionFrame_WithoutBlob_DefaultsToHidden()
        {
            MotionFrame frame = Capsule(0);

            Assert.False(frame.HasBlob);
            Assert.Equal(0, frame.BlobRadius);
        }

        [Fact]
        public void Build_WithoutBlob_KeepsSingleCapsuleLayer()
        {
            var frames = new List<MotionFrame> { Capsule(0), Capsule(1.0 / 60), Capsule(2.0 / 60) };

            string json = LottieWriter.Build(frames, 360, 60, 60);

            Assert.DoesNotContain("\"Blob\"", json);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement layers = doc.RootElement.GetProperty("layers");
            Assert.Equal(1, layers.GetArrayLength());
            Assert.Equal("Capsule", layers[0].GetProperty("nm").GetString());
        }

        [Fact]
        public void Build_WithBlob_AppendsEllipseLayerBehindCapsule()
        {
            double frame = 1.0 / 60;
            var frames = new List<MotionFrame> { CapsuleWithBlob(0, 9), CapsuleWithBlob(frame, 10) };

            string json = LottieWriter.Build(frames, 360, 60, 60);

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement layers = doc.RootElement.GetProperty("layers");
            Assert.Equal(2, layers.GetArrayLength());
            Assert.Equal("Capsule", layers[0].GetProperty("nm").GetString());
            Assert.Equal("Blob", layers[1].GetProperty("nm").GetString());

            JsonElement shape = layers[1].GetProperty("shapes")[0].GetProperty("it")[0];
            Assert.Equal("el", shape.GetProperty("ty").GetString());

            JsonElement size = shape.GetProperty("s");
            Assert.Equal(1, size.GetProperty("a").GetInt32());
            JsonElement first = size.GetProperty("k")[0].GetProperty("s");
            Assert.Equal(18, first[0].GetDouble(), 3);
            Assert.Equal(18, first[1].GetDouble(), 3);

            // 全程可见时不写透明度关键帧
            JsonElement opacity = layers[1].GetProperty("ks").GetProperty("o");
            Assert.Equal(0, opacity.GetProperty("a").GetInt32());
            Assert.Equal(100, opacity.GetProperty("k").GetInt32());
        }

        [Fact]
        public void Build_BlobAppearsMidway_AnimatesOpacityAndCarriesGeometry()
        {
            double frame = 1.0 / 60;
            var frames = new List<MotionFrame>
            {
                Capsule(0),
                Capsule(frame),
                CapsuleWithBlob(frame * 2, 8),
                CapsuleWithBlob(frame * 3, 9),
            };

            string json = LottieWriter.Build(frames, 360, 60, 60);

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement blob = doc.RootElement.GetProperty("layers")[1];
            JsonElement opacity = blob.GetProperty("ks").GetProperty("o");
            Assert.Equal(1, opacity.GetProperty("a").GetInt32());

            JsonElement keys = opacity.GetProperty("k");
            Assert.Equal(0, keys[0].GetProperty("s")[0].GetDouble());
            Assert.Equal(100, keys[2].GetProperty("s")[0].GetDouble());

            // 隐藏帧沿用第一颗可见小球的几何，避免淡入时从原点飞入
            JsonElement position = blob.GetProperty("ks").GetProperty("p");
            JsonElement firstPosition = position.GetProperty("k")[0].GetProperty("s");
            Assert.Equal(160, firstPosition[0].GetDouble(), 3);
            Assert.Equal(20, firstPosition[1].GetDouble(), 3);
        }

        [Fact]
        public void Build_BlobLifetime_RespectsCompositionFrameRate()
        {
            var frames = new List<MotionFrame> { CapsuleWithBlob(0, 9), CapsuleWithBlob(0.5, 9) };

            string json = LottieWriter.Build(frames, 360, 60, 30);

            using JsonDocument doc = JsonDocument.Parse(json);
            // 0.5s @ 30fps = 第 15 帧，op = 16
            Assert.Equal(16, doc.RootElement.GetProperty("op").GetInt32());
        }
    }
}
