using System;
using System.Collections.Generic;
using Pynelith.Island.Services.Blob;
using Xunit;

namespace Pynelith.Tests
{
    /// <summary>融球状态机：优先级仲裁、最小展示时长、回收去抖与一次性脉冲。</summary>
    public sealed class BlobCoordinatorTests
    {
        private sealed class FakeClock
        {
            public DateTime Now { get; private set; } = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            public void Advance(double milliseconds) => Now = Now.AddMilliseconds(milliseconds);
        }

        private static BlobState State(
            BlobKind kind,
            BlobTone tone = BlobTone.Blue,
            BlobGlyph glyph = BlobGlyph.Bell,
            TimeSpan? lifetime = null)
            => new BlobState(kind, tone, glyph, kind.ToString(), BlobAnchor.Right, lifetime);

        [Fact]
        public void Publish_FirstState_RaisesCreate()
        {
            var clock = new FakeClock();
            var coordinator = new BlobCoordinator(() => clock.Now);
            var events = new List<BlobChangeEventArgs>();
            coordinator.Changed += (_, e) => events.Add(e);

            coordinator.Publish(State(BlobKind.Microphone));

            Assert.True(coordinator.HasBlob);
            Assert.Equal(BlobKind.Microphone, coordinator.Current!.Kind);
            Assert.Single(events);
            Assert.Equal(BlobChangeKind.Create, events[0].Kind);
        }

        [Fact]
        public void LowerPriority_Publish_DoesNotReplaceCurrent()
        {
            var clock = new FakeClock();
            var coordinator = new BlobCoordinator(() => clock.Now);
            var events = new List<BlobChangeEventArgs>();
            coordinator.Changed += (_, e) => events.Add(e);

            coordinator.Publish(State(BlobKind.ScreenRecording));
            events.Clear();

            coordinator.Publish(State(BlobKind.Notification));

            Assert.Equal(BlobKind.ScreenRecording, coordinator.Current!.Kind);
            Assert.Empty(events);

            // 高优先级撤销后，排队中的通知自动接替（Update，而不是重新分离）
            coordinator.Withdraw(BlobKind.ScreenRecording);
            Assert.Equal(BlobKind.Notification, coordinator.Current!.Kind);
            Assert.Single(events);
            Assert.Equal(BlobChangeKind.Update, events[0].Kind);
        }

        [Fact]
        public void Republish_SameKindWithNewTone_RaisesUpdate()
        {
            var clock = new FakeClock();
            var coordinator = new BlobCoordinator(() => clock.Now);
            var events = new List<BlobChangeEventArgs>();
            coordinator.Changed += (_, e) => events.Add(e);

            coordinator.Publish(State(BlobKind.Microphone, BlobTone.Amber, BlobGlyph.Microphone));
            events.Clear();

            coordinator.Publish(State(BlobKind.Microphone, BlobTone.Red, BlobGlyph.RecordDot));

            Assert.Single(events);
            Assert.Equal(BlobChangeKind.Update, events[0].Kind);
            Assert.Equal(BlobTone.Red, coordinator.Current!.Tone);
        }

        [Fact]
        public void Withdraw_RespectsMinVisible_ThenDismissDebounce()
        {
            var clock = new FakeClock();
            var coordinator = new BlobCoordinator(() => clock.Now);
            var events = new List<BlobChangeEventArgs>();
            coordinator.Changed += (_, e) => events.Add(e);

            coordinator.Publish(State(BlobKind.Microphone));
            events.Clear();
            coordinator.Withdraw(BlobKind.Microphone);

            // 最小展示时长内不回收
            clock.Advance(500);
            coordinator.Tick();
            Assert.True(coordinator.HasBlob);

            // 刚过最小展示时长：开始 300ms 去抖，仍然展示
            clock.Advance(800);
            coordinator.Tick();
            Assert.True(coordinator.HasBlob);
            Assert.Empty(events);

            clock.Advance(299);
            coordinator.Tick();
            Assert.True(coordinator.HasBlob);

            clock.Advance(2);
            coordinator.Tick();
            Assert.False(coordinator.HasBlob);
            Assert.Single(events);
            Assert.Equal(BlobChangeKind.Dismiss, events[0].Kind);
        }

        [Fact]
        public void Ephemeral_ExpiresAfterLifetime()
        {
            var clock = new FakeClock();
            var coordinator = new BlobCoordinator(() => clock.Now);

            coordinator.Publish(State(
                BlobKind.Notification,
                BlobTone.Blue,
                BlobGlyph.Bell,
                TimeSpan.FromMilliseconds(1500)));

            clock.Advance(1499);
            coordinator.Tick();
            Assert.True(coordinator.HasBlob);

            // 到期后先移除状态，再走最小展示时长 + 去抖
            clock.Advance(2);
            coordinator.Tick();
            Assert.True(coordinator.HasBlob);

            clock.Advance(301);
            coordinator.Tick();
            Assert.False(coordinator.HasBlob);
        }

        [Fact]
        public void WithdrawAll_DismissesAfterDebounce()
        {
            var clock = new FakeClock();
            var coordinator = new BlobCoordinator(() => clock.Now);

            coordinator.Publish(State(BlobKind.Notification));
            clock.Advance(1300);

            coordinator.WithdrawAll();
            Assert.True(coordinator.HasBlob);

            clock.Advance(301);
            coordinator.Tick();
            Assert.False(coordinator.HasBlob);
        }

        [Fact]
        public void WithdrawAll_WhenEmpty_RaisesNothing()
        {
            var clock = new FakeClock();
            var coordinator = new BlobCoordinator(() => clock.Now);
            var events = new List<BlobChangeEventArgs>();
            coordinator.Changed += (_, e) => events.Add(e);

            coordinator.WithdrawAll();

            Assert.False(coordinator.HasBlob);
            Assert.Empty(events);
        }

        [Fact]
        public void Title_MatchesKind()
        {
            Assert.Equal("麦克风被占用", State(BlobKind.Microphone).Title);
            Assert.Equal("正在录屏", State(BlobKind.ScreenRecording).Title);
            Assert.Equal("性能告警", State(BlobKind.Performance).Title);
            Assert.Equal("新通知", State(BlobKind.Notification).Title);
            Assert.Equal("AI 助手", State(BlobKind.Siri).Title);
            Assert.Equal("插件反馈", State(BlobKind.Plugin).Title);
        }
    }
}
