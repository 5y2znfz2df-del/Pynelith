using System;
using System.Windows.Threading;

namespace Pynelith.Island.Services.Blob
{
    /// <summary>
    /// 屏幕录制监听：与麦克风同源，读 <c>graphicsCaptureProgrammatic</c> 隐私用量。
    ///
    /// 注意：Windows 只统计「程序化屏幕捕获」的部分实现（OBS、部分游戏录制、商店应用），
    /// 全屏独占 / 驱动层抓屏可能读不到。因此这是「尽力检测」，读不到就静默停用。
    /// </summary>
    public sealed class ScreenRecordingMonitor : IDisposable
    {
        private readonly DispatcherTimer _timer;
        private readonly Action<bool, string>? _changed;
        private readonly Action<string>? _log;
        private bool? _lastInUse;
        private string _lastApp = string.Empty;
        private bool _disposed;

        public ScreenRecordingMonitor(Action<bool, string>? changed, Action<string>? log = null)
        {
            _changed = changed;
            _log = log;
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _timer.Tick += (_, _) => Poll();
        }

        /// <summary>系统是否支持该统计。不支持时永远不产生事件。</summary>
        public bool IsSupported { get; private set; } = true;

        public void Start()
        {
            if (_disposed)
            {
                return;
            }

            Poll();
            _timer.Start();
        }

        public void Stop() => _timer.Stop();

        private void Poll()
        {
            PrivacyUsage usage;
            try
            {
                usage = PrivacyConsentReader.Read(PrivacyConsentReader.ScreenCaptureCategory);
            }
            catch (Exception)
            {
                return;
            }

            if (!usage.CategoryExists)
            {
                if (IsSupported)
                {
                    IsSupported = false;
                    _log?.Invoke("系统未提供录屏用量统计，录屏融球已停用");
                }

                _timer.Stop();
                return;
            }

            if (_lastInUse == usage.InUse && string.Equals(_lastApp, usage.AppName, StringComparison.Ordinal))
            {
                return;
            }

            _lastInUse = usage.InUse;
            _lastApp = usage.AppName;
            _changed?.Invoke(usage.InUse, usage.AppName);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer.Stop();
        }
    }
}
