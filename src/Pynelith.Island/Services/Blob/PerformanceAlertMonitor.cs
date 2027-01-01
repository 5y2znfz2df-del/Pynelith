using System;

namespace Pynelith.Island.Services.Blob
{
    /// <summary>性能告警来源。</summary>
    public enum PerformanceAlertKind
    {
        None = 0,
        Cpu = 1,
        Memory = 2,
    }

    /// <summary>
    /// 性能告警：CPU / 内存持续高于阈值时触发一次提醒。
    ///
    /// 设计取向：
    /// - 走 <see cref="SystemMetricsService.Updated"/> 事件，不额外轮询；
    /// - 必须「连续 N 秒」都超过阈值才算告警，避免单次尖峰误报；
    /// - 触发后进入冷却期，冷却内不再重复提醒，防止长期满载时不断弹球。
    /// </summary>
    public sealed class PerformanceAlertMonitor : IDisposable
    {
        private readonly SystemMetricsService _metrics;
        private readonly Action<PerformanceAlertKind, double, double>? _triggered;
        private readonly int _threshold;
        private readonly int _sustainedSeconds;
        private readonly TimeSpan _cooldown;
        private readonly Func<DateTime> _clock;
        private readonly object _sync = new object();
        private int _cpuStreak;
        private int _memoryStreak;
        private DateTime _lastAlertUtc = DateTime.MinValue;
        private bool _running;
        private bool _disposed;

        public PerformanceAlertMonitor(
            SystemMetricsService metrics,
            Action<PerformanceAlertKind, double, double>? triggered,
            int thresholdPercent = 85,
            int sustainedSeconds = 5,
            TimeSpan? cooldown = null,
            Func<DateTime>? clock = null)
        {
            _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            _triggered = triggered;
            _threshold = Math.Clamp(thresholdPercent, 50, 100);
            _sustainedSeconds = Math.Max(1, sustainedSeconds);
            _cooldown = cooldown ?? TimeSpan.FromSeconds(60);
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>当前阈值（百分比），设置页修改后重建本对象。</summary>
        public int Threshold => _threshold;

        public void Start()
        {
            if (_disposed || _running)
            {
                return;
            }

            _running = true;
            _metrics.Updated += OnMetricsUpdated;
        }

        public void Stop()
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            _metrics.Updated -= OnMetricsUpdated;
        }

        private void OnMetricsUpdated(object? sender, EventArgs e)
        {
            if (!_metrics.IsAvailable)
            {
                return;
            }

            PerformanceAlertKind kind;
            double cpu;
            double memory;
            DateTime now;

            lock (_sync)
            {
                cpu = _metrics.CpuPercent;
                memory = _metrics.MemoryPercent;

                _cpuStreak = cpu >= _threshold ? _cpuStreak + 1 : 0;
                _memoryStreak = memory >= _threshold ? _memoryStreak + 1 : 0;

                bool cpuAlert = _cpuStreak >= _sustainedSeconds;
                bool memoryAlert = _memoryStreak >= _sustainedSeconds;
                if (!cpuAlert && !memoryAlert)
                {
                    return;
                }

                now = _clock();
                if (now - _lastAlertUtc < _cooldown)
                {
                    return;
                }

                // 触发后清零连续计数：下一次告警需要重新攒满持续时间。
                _cpuStreak = 0;
                _memoryStreak = 0;
                _lastAlertUtc = now;

                // 两者都超阈值时，用占用更高的那个决定文案。
                if (cpuAlert && memoryAlert)
                {
                    kind = cpu >= memory ? PerformanceAlertKind.Cpu : PerformanceAlertKind.Memory;
                }
                else
                {
                    kind = cpuAlert ? PerformanceAlertKind.Cpu : PerformanceAlertKind.Memory;
                }
            }

            _triggered?.Invoke(kind, cpu, memory);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Stop();
        }
    }
}
