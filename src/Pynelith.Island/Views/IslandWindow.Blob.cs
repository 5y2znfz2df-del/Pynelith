using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Pynelith.Island.Configuration;
using Pynelith.Island.Models;
using Pynelith.Island.Services;
using Pynelith.Island.Services.Blob;
using Pynelith.Island.Services.Plugins;
using Pynelith.Island.Services.Siri;
using Pynelith.Plugins;

namespace Pynelith.Island.Views
{
    /// <summary>
    /// 融球（Blob）：主岛挤出的第二视觉层。
    ///
    /// 与主岛形变完全解耦：
    /// - 用独立 DispatcherTimer 驱动，不订阅 CompositionTarget.Rendering，
    ///   小球悬浮呼吸时主岛不会跟着持续重绘；
    /// - 只在有球或回收动画未结束期间运行，静止且无球时直接停表；
    /// - 省电档 / 兼容模式下关掉呼吸与闪烁，只保留分离与回收。
    ///
    /// 舞台边距在 ApplyWindowSize 中给窗口让出：左右对称加宽、只在底部加高，
    /// 因此胶囊在屏幕上的位置不受影响。
    /// </summary>
    public partial class IslandWindow
    {
        /// <summary>小球舞台左右各让出的宽度（DIP，缩放前）。</summary>
        private const double BlobStageWidth = 118;

        /// <summary>小球舞台在胶囊下方让出的高度（DIP，缩放前）。</summary>
        private const double BlobStageHeight = 78;

        /// <summary>点击小球后，对同一状态的静默时长，避免立刻又被检测器弹回来。</summary>
        private const double BlobMuteSeconds = 45;

        /// <summary>状态优先级仲裁与生命周期。</summary>
        private readonly BlobCoordinator _blobCoordinator = new BlobCoordinator();

        /// <summary>通知升级为融球的规则（应用白名单 + 关键词）。</summary>
        private readonly NotificationBlobRule _blobRule = new NotificationBlobRule();

        // 小球位置走绝对坐标弹簧：主岛形变时目标跟着移动，小球自然被“带”过去。
        private readonly SpringChannel _blobX = new SpringChannel { Zeta = 0.76 };
        private readonly SpringChannel _blobY = new SpringChannel { Zeta = 0.76 };

        // 体积从 0 长到 1（回收时反向），分离进度驱动桥接强度与波纹。
        // 分离比位置慢半拍：球先被甩到悬停位，细颈再慢慢拉长、收细、掐断，才有液体拉丝的感觉。
        private readonly SpringChannel _blobGrow = new SpringChannel { Zeta = 0.72 };
        private readonly SpringChannel _blobSeparate = new SpringChannel { Zeta = 0.80, Response = 0.24 };

        // 每次状态更新弹跳一次：从 1 衰回 0，欠阻尼带来一次回弹。
        private readonly SpringChannel _blobBump = new SpringChannel { Zeta = 0.50 };

        private readonly Dictionary<BlobKind, DateTime> _blobMuteUntil =
            new Dictionary<BlobKind, DateTime>();

        private DispatcherTimer? _blobTimer;
        private PrivacyUsageMonitor? _micMonitor;
        private PrivacyUsageMonitor? _cameraMonitor;
        private ScreenRecordingMonitor? _screenMonitor;
        private PerformanceAlertMonitor? _perfMonitor;
        private int _appliedBlobThreshold = -1;

        private BlobKind _blobKind = BlobKind.Notification;
        private BlobAnchor _blobAnchor = BlobAnchor.Right;
        private bool _blobActive;
        private bool _blobHovering;

        private long _blobClockStart = Stopwatch.GetTimestamp();
        private long _blobLastTick = Stopwatch.GetTimestamp();

        // 0 = 本轮还没播波纹；>0 = 波纹播放中；-1 = 本轮已播完
        private long _blobRippleStart;

        /// <summary>构造函数末尾调用：装配命中区与协调器事件。</summary>
        private void InitBlob()
        {
            _blobCoordinator.Changed += OnBlobChanged;
            _plugins.BlobRequested += OnPluginBlobRequested;

            BlobHit.Cursor = Cursors.Hand;
            BlobHit.MouseEnter += OnBlobMouseEnter;
            BlobHit.MouseLeave += OnBlobMouseLeave;
            BlobHit.MouseLeftButtonDown += OnBlobClick;
            BlobHit.ContextMenu = BuildBlobMenu();
        }

        private ContextMenu BuildBlobMenu()
        {
            var menu = new ContextMenu();

            var settings = new MenuItem { Header = "打开融球设置" };
            settings.Click += OnOpenSettings;
            menu.Items.Add(settings);

            var dismiss = new MenuItem { Header = "收起提醒" };
            dismiss.Click += (_, _) => DismissBlobFromUser();
            menu.Items.Add(dismiss);

            return menu;
        }

        #region 检测器装配

        /// <summary>按配置启停全部检测器。配置变更与启动各调用一次。</summary>
        private void ApplyBlobServices()
        {
            bool on = Config.EnableBlobIndicator;

            // 让插件侧提前知道总开关：关闭时 ShowBlob 直接返回 false
            _plugins.BlobEnabled = on;

            if (on && Config.BlobMicrophone)
            {
                if (_micMonitor == null)
                {
                    _micMonitor = new PrivacyUsageMonitor(
                        PrivacyConsentReader.MicrophoneCategory, "麦克风", OnMicrophoneChanged, BlobLog);
                }

                _micMonitor.Start();
            }
            else
            {
                _micMonitor?.Dispose();
                _micMonitor = null;
                WithdrawBlob(BlobKind.Microphone);
            }

            if (on && Config.BlobCamera)
            {
                if (_cameraMonitor == null)
                {
                    _cameraMonitor = new PrivacyUsageMonitor(
                        PrivacyConsentReader.CameraCategory, "摄像头", OnCameraChanged, BlobLog);
                }

                _cameraMonitor.Start();
            }
            else
            {
                _cameraMonitor?.Dispose();
                _cameraMonitor = null;
                WithdrawBlob(BlobKind.Camera);
            }

            if (on && Config.BlobScreenRecording)
            {
                if (_screenMonitor == null)
                {
                    _screenMonitor = new ScreenRecordingMonitor(OnScreenRecordingChanged, BlobLog);
                }

                _screenMonitor.Start();
            }
            else
            {
                _screenMonitor?.Dispose();
                _screenMonitor = null;
                WithdrawBlob(BlobKind.ScreenRecording);
            }

            int threshold = Config.BlobPerformanceThreshold;
            if (on && Config.BlobPerformance)
            {
                if (_perfMonitor == null || _appliedBlobThreshold != threshold)
                {
                    _perfMonitor?.Dispose();
                    _perfMonitor = new PerformanceAlertMonitor(_metrics, OnPerformanceAlert, threshold);
                    _perfMonitor.Start();
                    _appliedBlobThreshold = threshold;
                }
            }
            else
            {
                _perfMonitor?.Dispose();
                _perfMonitor = null;
                _appliedBlobThreshold = -1;
                WithdrawBlob(BlobKind.Performance);
            }

            _blobRule.SetApps(NotificationBlobRule.ParseList(Config.BlobNotificationApps));
            _blobRule.SetKeywords(NotificationBlobRule.ParseList(Config.BlobNotificationKeywords));

            if (!on || !Config.BlobNotification)
            {
                WithdrawBlob(BlobKind.Notification);
            }

            if (!on || !Config.BlobSiri)
            {
                WithdrawBlob(BlobKind.Siri);
            }

            if (!on || !Config.BlobPlugin)
            {
                WithdrawBlob(BlobKind.Plugin);
            }

            if (!on)
            {
                _blobCoordinator.WithdrawAll();
            }
        }

        private static void BlobLog(string message) => Debug.WriteLine("[blob] " + message);

        private void OnMicrophoneChanged(bool inUse, string app)
        {
            if (!inUse)
            {
                WithdrawBlob(BlobKind.Microphone);
                return;
            }

            string hint = string.IsNullOrWhiteSpace(app)
                ? "有应用正在使用麦克风"
                : app + " 正在使用麦克风";

            PublishBlob(new BlobState(
                BlobKind.Microphone, BlobTone.Amber, BlobGlyph.Microphone, hint, BlobAnchor.Right));
        }

        private void OnCameraChanged(bool inUse, string app)
        {
            if (!inUse)
            {
                WithdrawBlob(BlobKind.Camera);
                return;
            }

            string hint = string.IsNullOrWhiteSpace(app)
                ? "有应用正在使用摄像头"
                : app + " 正在使用摄像头";

            PublishBlob(new BlobState(
                BlobKind.Camera, BlobTone.Green, BlobGlyph.Camera, hint, BlobAnchor.Right));
        }

        private void OnScreenRecordingChanged(bool recording, string app)
        {
            if (!recording)
            {
                WithdrawBlob(BlobKind.ScreenRecording);
                return;
            }

            string hint = string.IsNullOrWhiteSpace(app)
                ? "屏幕正在被录制"
                : app + " 正在录制屏幕";

            PublishBlob(new BlobState(
                BlobKind.ScreenRecording, BlobTone.Red, BlobGlyph.RecordDot, hint, BlobAnchor.Right));
        }

        private void OnPerformanceAlert(PerformanceAlertKind kind, double cpu, double memory)
        {
            string hint = kind == PerformanceAlertKind.Cpu
                ? "CPU 持续高于 " + Config.BlobPerformanceThreshold + "%"
                : "内存占用持续高于 " + Config.BlobPerformanceThreshold + "%";

            // 性能告警是一次性提醒：6 秒后自动收回，不长期占着小球。
            PublishBlob(new BlobState(
                BlobKind.Performance, BlobTone.Yellow, BlobGlyph.Warning, hint,
                BlobAnchor.Left, TimeSpan.FromSeconds(6)));
        }

        /// <summary>通知入口调用：只有命中规则的通知才升级为融球。</summary>
        private void MaybePublishNotificationBlob(NotificationItem item)
        {
            if (!Config.EnableBlobIndicator || !Config.BlobNotification || !_blobRule.ShouldPromote(item))
            {
                return;
            }

            string text = NormalizeMessage(item.FullText);
            if (text.Length > 26)
            {
                text = text.Substring(0, 26) + "…";
            }

            PublishBlob(new BlobState(
                BlobKind.Notification, BlobTone.Blue, BlobGlyph.Bell,
                text.Length == 0 ? item.AppName : text,
                BlobAnchor.TopRight, TimeSpan.FromSeconds(4.5)));
        }

        /// <summary>插件动作反馈：成功绿、失败红，短脉冲后自动收回。</summary>
        internal void PublishPluginBlob(bool success, string message)
        {
            PublishBlob(new BlobState(
                BlobKind.Plugin,
                success ? BlobTone.Green : BlobTone.Critical,
                success ? BlobGlyph.Check : BlobGlyph.Cross,
                message ?? string.Empty,
                BlobAnchor.BottomRight,
                TimeSpan.FromSeconds(2.4)));
        }

        /// <summary>插件通过 IBlobIndicatorHost 请求的融球提示（可能来自后台线程）。</summary>
        private void OnPluginBlobRequested(object? sender, PluginBlobEventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPluginBlobRequested(sender, e)));
                return;
            }

            BlobKind kind = MapBlobKind(e.Kind);
            if (!e.Show)
            {
                WithdrawBlob(kind);
                return;
            }

            BlobAnchor anchor;
            switch (kind)
            {
                case BlobKind.Notification:
                    anchor = BlobAnchor.TopRight;
                    break;
                case BlobKind.Performance:
                    anchor = BlobAnchor.Left;
                    break;
                default:
                    anchor = BlobAnchor.BottomRight;
                    break;
            }

            TimeSpan? lifetime = e.Seconds > 0
                ? TimeSpan.FromSeconds(Math.Clamp(e.Seconds, 1, 60))
                : (TimeSpan?)null;

            PublishBlob(new BlobState(
                kind, MapBlobTone(e.Tone), MapBlobGlyph(e.Glyph), e.Hint, anchor, lifetime));
        }

        private static BlobKind MapBlobKind(BlobNoticeKind kind)
        {
            switch (kind)
            {
                case BlobNoticeKind.Notification:
                    return BlobKind.Notification;
                case BlobNoticeKind.Performance:
                    return BlobKind.Performance;
                case BlobNoticeKind.Siri:
                    return BlobKind.Siri;
                case BlobNoticeKind.Microphone:
                    return BlobKind.Microphone;
                case BlobNoticeKind.ScreenRecording:
                    return BlobKind.ScreenRecording;
                default:
                    return BlobKind.Plugin;
            }
        }

        private static BlobTone MapBlobTone(BlobNoticeTone tone)
        {
            switch (tone)
            {
                case BlobNoticeTone.Red:
                    return BlobTone.Red;
                case BlobNoticeTone.Amber:
                    return BlobTone.Amber;
                case BlobNoticeTone.Yellow:
                    return BlobTone.Yellow;
                case BlobNoticeTone.Violet:
                    return BlobTone.Violet;
                case BlobNoticeTone.Green:
                    return BlobTone.Green;
                case BlobNoticeTone.Critical:
                    return BlobTone.Critical;
                default:
                    return BlobTone.Blue;
            }
        }

        private static BlobGlyph MapBlobGlyph(BlobNoticeGlyph glyph)
        {
            switch (glyph)
            {
                case BlobNoticeGlyph.Microphone:
                    return BlobGlyph.Microphone;
                case BlobNoticeGlyph.RecordDot:
                    return BlobGlyph.RecordDot;
                case BlobNoticeGlyph.Warning:
                    return BlobGlyph.Warning;
                case BlobNoticeGlyph.Wave:
                    return BlobGlyph.Wave;
                case BlobNoticeGlyph.Check:
                    return BlobGlyph.Check;
                case BlobNoticeGlyph.Cross:
                    return BlobGlyph.Cross;
                default:
                    return BlobGlyph.Bell;
            }
        }

        /// <summary>Siri 状态 → 融球：不抢主岛焦点，只在边缘给一个副状态。</summary>
        private void UpdateSiriBlob(SiriState state)
        {
            switch (state)
            {
                case SiriState.Listening:
                    PublishBlob(new BlobState(
                        BlobKind.Siri, BlobTone.Red, BlobGlyph.Wave, "正在录音", BlobAnchor.BottomRight));
                    break;

                case SiriState.Transcribing:
                    PublishBlob(new BlobState(
                        BlobKind.Siri, BlobTone.Blue, BlobGlyph.Wave, "识别中", BlobAnchor.BottomRight));
                    break;

                case SiriState.Thinking:
                    PublishBlob(new BlobState(
                        BlobKind.Siri, BlobTone.Violet, BlobGlyph.Wave, "思考中", BlobAnchor.BottomRight));
                    break;

                case SiriState.Streaming:
                    PublishBlob(new BlobState(
                        BlobKind.Siri, BlobTone.Blue, BlobGlyph.Wave, "回复中", BlobAnchor.BottomRight));
                    break;

                case SiriState.Answered:
                    PublishBlob(new BlobState(
                        BlobKind.Siri, BlobTone.Green, BlobGlyph.Check, "回复完成",
                        BlobAnchor.BottomRight, TimeSpan.FromSeconds(2.4)));
                    break;

                case SiriState.Error:
                    PublishBlob(new BlobState(
                        BlobKind.Siri, BlobTone.Critical, BlobGlyph.Cross, "出错了",
                        BlobAnchor.BottomRight, TimeSpan.FromSeconds(3)));
                    break;

                default:
                    WithdrawBlob(BlobKind.Siri);
                    break;
            }
        }

        private void PublishBlob(BlobState state)
        {
            if (!Config.EnableBlobIndicator || !IsBlobKindEnabled(state.Kind))
            {
                return;
            }

            if (_blobMuteUntil.TryGetValue(state.Kind, out DateTime until))
            {
                if (DateTime.UtcNow < until)
                {
                    return;
                }

                _blobMuteUntil.Remove(state.Kind);
            }

            _blobCoordinator.Publish(state);
        }

        private void WithdrawBlob(BlobKind kind) => _blobCoordinator.Withdraw(kind);

        private bool IsBlobKindEnabled(BlobKind kind)
        {
            switch (kind)
            {
                case BlobKind.Microphone:
                    return Config.BlobMicrophone;
                case BlobKind.Camera:
                    return Config.BlobCamera;
                case BlobKind.ScreenRecording:
                    return Config.BlobScreenRecording;
                case BlobKind.Performance:
                    return Config.BlobPerformance;
                case BlobKind.Notification:
                    return Config.BlobNotification;
                case BlobKind.Siri:
                    return Config.BlobSiri;
                case BlobKind.Plugin:
                    return Config.BlobPlugin;
                default:
                    return true;
            }
        }

        #endregion

        #region 显示 / 回收

        private void OnBlobChanged(object? sender, BlobChangeEventArgs e)
        {
            if (e.Kind == BlobChangeKind.Dismiss)
            {
                BeginBlobRetract();
                return;
            }

            BlobState? state = e.State ?? _blobCoordinator.Current;
            if (state == null)
            {
                BeginBlobRetract();
                return;
            }

            bool fresh = !_blobActive;
            _blobActive = true;
            _blobKind = state.Kind;
            _blobAnchor = state.Anchor;

            BlobBall.Tone = state.Tone;
            BlobBridge.Tone = state.Tone;
            UpdateBlobHover(state);

            if (fresh)
            {
                // 先从一个很小的“笔尖”在主岛边缘冒出，再由弹簧甩到悬浮位置。
                ResolveBlobTarget(state.Anchor, true, out Point attach, out _);
                _blobX.SnapTo(attach.X);
                _blobY.SnapTo(attach.Y);
                _blobGrow.SnapTo(0.25);
                _blobSeparate.SnapTo(0);
                _blobBump.SnapTo(0);
                _blobRippleStart = 0;
                _blobClockStart = Stopwatch.GetTimestamp();
                BlobLayer.Visibility = Visibility.Visible;
            }
            else
            {
                // 已有小球时切换状态：不重复分离，只弹跳一次并换色。
                _blobBump.SnapTo(1);
            }

            _blobGrow.SetTarget(1);
            _blobSeparate.SetTarget(1);
            _blobBump.SetTarget(0);

            // 命中区位置由 RenderBlob 逐帧同步，这里先起表即可
            EnsureBlobTimer();
        }

        private void BeginBlobRetract()
        {
            if (!_blobActive && BlobLayer.Visibility != Visibility.Visible)
            {
                return;
            }

            _blobActive = false;
            _blobHovering = false;
            BlobHover.Visibility = Visibility.Collapsed;
            BlobHit.Visibility = Visibility.Collapsed;

            // 收回去时位置对准主岛锚点，视觉上就是“融回主岛”。
            ResolveBlobTarget(_blobAnchor, true, out Point attach, out _);
            _blobX.SetTarget(attach.X);
            _blobY.SetTarget(attach.Y);
            _blobGrow.SetTarget(0);
            _blobSeparate.SetTarget(0);
            _blobBump.SnapTo(0);

            EnsureBlobTimer();
        }

        private void DismissBlobFromUser()
        {
            BlobState? state = _blobCoordinator.Current;
            if (state == null)
            {
                return;
            }

            _blobMuteUntil[state.Kind] = DateTime.UtcNow.AddSeconds(BlobMuteSeconds);
            _blobCoordinator.Withdraw(state.Kind);
        }

        private void OnBlobClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;

            BlobState? state = _blobCoordinator.Current;
            if (state != null)
            {
                _blobMuteUntil[state.Kind] = DateTime.UtcNow.AddSeconds(BlobMuteSeconds);
                _blobCoordinator.Withdraw(state.Kind);
            }

            if (string.Equals(Config.BlobClickAction, BlobClickActions.ExpandIsland, StringComparison.Ordinal))
            {
                SetDetail(true);
            }
            else
            {
                OpenBlobPrivacySettings(state);
            }
        }

        private void OpenBlobPrivacySettings(BlobState? state)
        {
            string uri = state != null && state.Kind == BlobKind.Microphone
                ? "ms-settings:privacy-microphone"
                : "ms-settings:privacy";

            try
            {
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                BlobLog("打开隐私设置失败：" + ex.Message);
            }
        }

        private void OnBlobMouseEnter(object sender, MouseEventArgs e)
        {
            _blobHovering = true;
            EnsureBlobTimer();
        }

        private void OnBlobMouseLeave(object sender, MouseEventArgs e)
        {
            _blobHovering = false;
            BlobHover.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region 逐帧绘制

        private void EnsureBlobTimer()
        {
            if (_hiddenByFullscreen || !IsLoaded)
            {
                return;
            }

            if (_blobTimer == null)
            {
                _blobTimer = new DispatcherTimer(DispatcherPriority.Render);
                _blobTimer.Tick += (_, _) => Guarded(OnBlobTick);
            }

            _blobTimer.Interval = BlobFrameInterval();
            if (!_blobTimer.IsEnabled)
            {
                _blobLastTick = Stopwatch.GetTimestamp();
                _blobTimer.Start();
            }
        }

        private TimeSpan BlobFrameInterval()
        {
            int fps = Math.Clamp(Math.Min(Config.AnimationFps, _tuning.MaxFps), 15, 60);

            // 融球是短时的位移 + 形变动画，低帧率下会明显一顿一顿；
            // 省电档 / 兼容模式保持用户设定，其余情况把帧率托到 50 以上。
            bool smooth = _quality.Level != AnimationProfile.Eco && !Config.ScreenshotCompatible;
            if (smooth)
            {
                fps = Math.Max(fps, 50);
            }

            return TimeSpan.FromMilliseconds(1000.0 / fps);
        }

        private void OnBlobTick()
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - _blobLastTick) / (double)Stopwatch.Frequency;
            _blobLastTick = now;

            // 生命周期（最小展示、去抖回收、临时状态到期）都在协调器里推进
            _blobCoordinator.Tick();
            RenderBlob(Math.Clamp(dt, 0, MaxFrameDelta));
        }

        private void RenderBlob(double dt)
        {
            bool settled = _blobX.Advance(dt);
            settled &= _blobY.Advance(dt);
            settled &= _blobGrow.Advance(dt);
            settled &= _blobBump.Advance(dt);
            settled &= _blobSeparate.Advance(dt);

            if (!_blobActive && settled)
            {
                BlobBall.Radius = 0;
                BlobBall.Attach = 0;
                BlobBall.InvalidateVisual();
                BlobBridge.Ripple = 0;
                BlobBridge.InvalidateVisual();
                BlobLayer.Visibility = Visibility.Collapsed;
                _blobTimer?.Stop();
                return;
            }

            double scale = Math.Max(0.5, Config.GlobalScale);
            double baseRadius = BlobBallRadius(scale);

            double time = (Stopwatch.GetTimestamp() - _blobClockStart) / (double)Stopwatch.Frequency;
            bool animated = _quality.Level != AnimationProfile.Eco && !Config.ScreenshotCompatible;

            double breath = animated ? Math.Sin(time * 3.1) * 0.028 : 0;
            double floatY = animated ? Math.Sin(time * 1.7) * 0.7 : 0;
            double bump = Math.Clamp(_blobBump.Value, -0.25, 1);
            double grow = Math.Clamp(_blobGrow.Value, 0, 1.08);
            double radius = baseRadius * grow * (1 + breath + 0.16 * bump);

            if (radius <= 0.5)
            {
                BlobBall.Radius = 0;
                BlobBall.Attach = 0;
                BlobBall.InvalidateVisual();
                BlobBridge.Ripple = 0;
                BlobBridge.InvalidateVisual();

                if (!_blobActive)
                {
                    BlobLayer.Visibility = Visibility.Collapsed;
                    _blobTimer?.Stop();
                }

                return;
            }

            var center = new Point(_blobX.Value, _blobY.Value + floatY);
            Rect island = BlobIslandRect();

            double glyphOpacity = 1;
            if (_blobKind == BlobKind.ScreenRecording && animated)
            {
                // 录制红点闪烁：0.35 ~ 1.0 之间呼吸
                glyphOpacity = 0.35 + 0.65 * (0.5 + 0.5 * Math.Sin(time * 5.2));
            }

            BlobBall.Center = center;
            BlobBall.Radius = radius;
            BlobBall.Glow = 0.55 + 0.45 * Math.Clamp(_blobSeparate.Value, 0, 1);
            // 状态圆点缓慢呼吸，录屏时改用更快的闪烁
            BlobBall.Pulse = animated ? 0.5 + 0.5 * Math.Sin(time * 1.3) : 0.5;
            BlobBall.DotOpacity = glyphOpacity;

            double strength = Math.Clamp(1 - _blobSeparate.Value * 1.08, 0, 1)
                              * Math.Clamp(_blobGrow.Value, 0, 1);
            if (strength < 0.02)
            {
                strength = 0;
            }

            // 融合强度交给小球自己：由它把「圆」换成场函数的等值面剪影
            BlobBall.IslandRect = island;
            BlobBall.Attach = strength;
            BlobBall.InvalidateVisual();

            // 波纹进度没变时（绝大多数帧）不必让桥接层重绘
            double ripple = NextBlobRipple();
            BlobBridge.IslandRect = island;
            BlobBridge.BallCenter = center;
            BlobBridge.BallRadius = radius;
            if (BlobBridge.Ripple != ripple)
            {
                BlobBridge.Ripple = ripple;
                BlobBridge.InvalidateVisual();
            }

            // 主岛形变（展开 / 消息面板）时目标跟着走，小球贴住当前边缘
            if (_blobActive)
            {
                ResolveBlobTarget(_blobAnchor, false, out _, out Point target);
                _blobX.SetTarget(target.X);
                _blobY.SetTarget(target.Y);
            }

            double hitSize = Math.Max(18, radius * 2.6);
            BlobHit.Width = hitSize;
            BlobHit.Height = hitSize;
            Canvas.SetLeft(BlobHit, center.X - hitSize / 2);
            Canvas.SetTop(BlobHit, center.Y - hitSize / 2);
            BlobHit.Visibility = _blobActive ? Visibility.Visible : Visibility.Collapsed;

            if (_blobActive && _blobHovering && Config.BlobHoverPreview)
            {
                PositionBlobHover(center, radius);
            }
            else if (BlobHover.Visibility != Visibility.Collapsed)
            {
                BlobHover.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>分离进度越过 0.9 时播一次波纹，返回 0..1 的进度。</summary>
        private double NextBlobRipple()
        {
            long now = Stopwatch.GetTimestamp();

            if (_blobActive && _blobSeparate.Value >= 0.9 && _blobRippleStart == 0)
            {
                _blobRippleStart = now;
            }

            if (_blobRippleStart <= 0)
            {
                return 0;
            }

            double progress = (now - _blobRippleStart) / (double)Stopwatch.Frequency / 0.55;
            if (progress >= 1)
            {
                _blobRippleStart = -1;
                return 0;
            }

            return Math.Clamp(progress, 0, 1);
        }

        private void PositionBlobHover(Point center, double radius)
        {
            BlobHover.Visibility = Visibility.Visible;
            BlobHover.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            Size size = BlobHover.DesiredSize;
            if (size.Width <= 0 || size.Height <= 0)
            {
                return;
            }

            double left = center.X - size.Width / 2;
            double top = center.Y + radius + 8;

            if (top + size.Height > ActualHeight - 2)
            {
                top = center.Y - radius - 8 - size.Height;
            }

            left = Math.Clamp(left, 2, Math.Max(2, ActualWidth - size.Width - 2));
            top = Math.Clamp(top, 2, Math.Max(2, ActualHeight - size.Height - 2));

            Canvas.SetLeft(BlobHover, left);
            Canvas.SetTop(BlobHover, top);
        }

        private void UpdateBlobHover(BlobState state)
        {
            BlobHoverTitle.Text = state.Title;

            bool hasHint = !string.IsNullOrWhiteSpace(state.Hint);
            BlobHoverHint.Text = hasHint ? state.Hint : string.Empty;
            BlobHoverHint.Visibility = hasHint ? Visibility.Visible : Visibility.Collapsed;

            // 标题跟随状态色：一眼就能对上小球的颜色含义
            BlobHoverTitle.Foreground = new SolidColorBrush(BlobPalette.ToneColor(state.Tone));
        }

        #endregion

        #region 几何

        /// <summary>
        /// 小球基础半径：直径默认与胶囊等高（BlobDiameterRatio = 1）。
        /// 上限受舞台高度约束，否则球会被窗口边缘裁掉。
        /// </summary>
        private double BlobBallRadius(double scale)
        {
            double radius = Config.CollapsedHeight * Config.BlobDiameterRatio * 0.5 * scale;
            return Math.Clamp(radius, 6 * scale, BlobStageHeight * 0.5 * scale);
        }

        /// <summary>胶囊当前所在的矩形（BlobLayer 坐标系，含入场位移）。</summary>
        private Rect BlobIslandRect()
        {
            double width = CapsuleHost.ActualWidth;
            double height = CapsuleHost.ActualHeight;

            if (width <= 0.5 || height <= 0.5)
            {
                width = CapsuleHost.Width;
                height = CapsuleHost.Height;
            }

            if (double.IsNaN(width) || width <= 0)
            {
                width = 124;
            }

            if (double.IsNaN(height) || height <= 0)
            {
                height = 24;
            }

            Point origin = CapsuleHost.TranslatePoint(new Point(0, 0), BlobLayer);
            return new Rect(origin.X, origin.Y, width, height);
        }

        /// <summary>
        /// 计算小球的目标位置。<paramref name="attached"/> 为 true 时返回贴边点（分离起点 / 回收终点）。
        /// </summary>
        private void ResolveBlobTarget(BlobAnchor anchor, bool attached, out Point attach, out Point target)
        {
            Rect island = BlobIslandRect();
            double scale = Math.Max(0.5, Config.GlobalScale);
            double r = BlobBallRadius(scale);
            double gap = Math.Max(2, r * 0.38);
            double midY = island.Top + island.Height / 2;

            switch (anchor)
            {
                case BlobAnchor.Left:
                    attach = new Point(island.Left + r * 0.55, midY);
                    target = new Point(island.Left - gap - r * 0.9, midY);
                    break;

                case BlobAnchor.TopRight:
                    attach = new Point(island.Right - r * 0.35, island.Top + r * 0.75);
                    target = new Point(island.Right + gap + r * 0.85, island.Top + r * 1.1);
                    break;

                case BlobAnchor.BottomRight:
                    attach = new Point(island.Right - r * 0.55, island.Bottom - r * 0.35);
                    target = new Point(island.Right - r * 0.35, island.Bottom + gap + r * 0.9);
                    break;

                default:
                    attach = new Point(island.Right - r * 0.55, midY);
                    target = new Point(island.Right + gap + r * 0.9, midY);
                    break;
            }

            target = new Point(
                Math.Clamp(target.X, r + 1, Math.Max(r + 1, ActualWidth - r - 1)),
                Math.Clamp(target.Y, r + 1, Math.Max(r + 1, ActualHeight - r - 1)));

            if (attached)
            {
                target = attach;
            }
        }

        #endregion

        #region 档位与释放

        /// <summary>动画档位变化时同步融球通道（由 ApplyAnimationQuality 调用）。</summary>
        private void ApplyBlobTuning()
        {
            bool eased = _tuning.EasedAll || _tuning.EaseSecondary;
            double subStep = _tuning.SubStepSeconds;

            _blobX.Eased = eased;
            _blobY.Eased = eased;
            _blobGrow.Eased = eased;
            _blobSeparate.Eased = eased;

            // 弹跳靠弹簧过冲，缓动没有回弹，始终保留弹簧
            _blobBump.Eased = false;

            _blobX.SubStepSeconds = subStep;
            _blobY.SubStepSeconds = subStep;
            _blobGrow.SubStepSeconds = subStep;
            _blobSeparate.SubStepSeconds = subStep;
            _blobBump.SubStepSeconds = subStep;

            if (_blobTimer != null && _blobTimer.IsEnabled)
            {
                _blobTimer.Interval = BlobFrameInterval();
            }
        }

        /// <summary>全屏隐藏时停表；小球状态保留，恢复后继续。</summary>
        private void SuspendBlobTimer() => _blobTimer?.Stop();

        /// <summary>从全屏恢复：还有球或回收未结束时重新起表。</summary>
        private void ResumeBlobTimer()
        {
            if (_blobActive || BlobLayer.Visibility == Visibility.Visible)
            {
                EnsureBlobTimer();
            }
        }

        private void DisposeBlob()
        {
            _blobCoordinator.Changed -= OnBlobChanged;
            _plugins.BlobRequested -= OnPluginBlobRequested;
            _blobTimer?.Stop();
            _blobTimer = null;

            _micMonitor?.Dispose();
            _micMonitor = null;
            _cameraMonitor?.Dispose();
            _cameraMonitor = null;
            _screenMonitor?.Dispose();
            _screenMonitor = null;
            _perfMonitor?.Dispose();
            _perfMonitor = null;
        }

        #endregion
    }
}
