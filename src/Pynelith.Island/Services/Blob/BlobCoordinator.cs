using System;
using System.Collections.Generic;

namespace Pynelith.Island.Services.Blob
{
    /// <summary>融球变化类型。</summary>
    public enum BlobChangeKind
    {
        /// <summary>从主岛分离出小球。</summary>
        Create,

        /// <summary>小球已在，只换颜色 / 图标 / 文案。</summary>
        Update,

        /// <summary>小球融回主岛。</summary>
        Dismiss,
    }

    public sealed class BlobChangeEventArgs : EventArgs
    {
        public BlobChangeEventArgs(BlobChangeKind kind, BlobState? state)
        {
            Kind = kind;
            State = state;
        }

        public BlobChangeKind Kind { get; }

        public BlobState? State { get; }
    }

    /// <summary>
    /// 融球状态机：收集所有检测器发布的状态，按优先级仲裁出「当前该显示哪一个」，
    /// 并负责创建 / 更新 / 回收的时机（最小展示时长 + 回收去抖）。
    ///
    /// 线程约定：所有方法都在 UI 线程调用（检测器用 DispatcherTimer 或在宿主回调里切换线程）。
    /// </summary>
    public sealed class BlobCoordinator
    {
        /// <summary>小球至少展示这么久，避免状态抖动导致反复分离 / 回收。</summary>
        public static readonly TimeSpan MinVisible = TimeSpan.FromMilliseconds(1200);

        /// <summary>状态消失后等这么久再回收，期间恢复则取消。</summary>
        public static readonly TimeSpan DismissDebounce = TimeSpan.FromMilliseconds(300);

        private readonly Dictionary<BlobKind, BlobState> _active = new Dictionary<BlobKind, BlobState>();
        private readonly Dictionary<BlobKind, DateTime> _publishedAtUtc = new Dictionary<BlobKind, DateTime>();
        private readonly Func<DateTime> _clock;
        private BlobState? _current;
        private DateTime _shownAtUtc;
        private DateTime? _dismissAtUtc;

        public BlobCoordinator(Func<DateTime>? clock = null)
        {
            _clock = clock ?? (() => DateTime.UtcNow);
        }

        public event EventHandler<BlobChangeEventArgs>? Changed;

        /// <summary>当前正在展示的状态；没有小球时为 null。</summary>
        public BlobState? Current => _current;

        /// <summary>是否已有小球（用于决定点击 / 悬停是否命中）。</summary>
        public bool HasBlob => _current != null;

        /// <summary>发布或更新一个状态。同 kind 覆盖。</summary>
        public void Publish(BlobState state)
        {
            if (state == null)
            {
                return;
            }

            _active[state.Kind] = state;
            _publishedAtUtc[state.Kind] = _clock();
            Evaluate(_clock());
        }

        /// <summary>撤销某个状态（检测器认为条件已结束）。</summary>
        public void Withdraw(BlobKind kind)
        {
            _publishedAtUtc.Remove(kind);
            if (_active.Remove(kind))
            {
                Evaluate(_clock());
            }
        }

        public void WithdrawAll()
        {
            if (_active.Count == 0)
            {
                return;
            }

            _active.Clear();
            _publishedAtUtc.Clear();
            Evaluate(_clock());
        }

        /// <summary>
        /// 由逐帧循环或 1 秒定时器调用：处理一次性脉冲到期与回收去抖。
        /// </summary>
        public void Tick()
        {
            DateTime now = _clock();
            List<BlobKind>? expired = null;

            foreach (KeyValuePair<BlobKind, BlobState> pair in _active)
            {
                TimeSpan? lifetime = pair.Value.Lifetime;
                if (!lifetime.HasValue)
                {
                    continue;
                }

                // 正在展示的脉冲从「开始展示」计时；排队中的从「发布」计时，
                // 避免积压的一次性状态永远轮不到。
                DateTime startUtc = _current != null && _current.Kind == pair.Key
                    ? _shownAtUtc
                    : _publishedAtUtc[pair.Key];

                if (now - startUtc >= lifetime.Value)
                {
                    (expired ??= new List<BlobKind>()).Add(pair.Key);
                }
            }

            if (expired != null)
            {
                foreach (BlobKind kind in expired)
                {
                    _active.Remove(kind);
                    _publishedAtUtc.Remove(kind);
                }
            }

            Evaluate(now);
        }

        private void Evaluate(DateTime now)
        {
            BlobState? candidate = PickCandidate();

            if (candidate != null)
            {
                _dismissAtUtc = null;

                if (_current == null)
                {
                    Show(candidate, BlobChangeKind.Create, now);
                    return;
                }

                if (!candidate.SameAs(_current)
                    && (!_active.ContainsKey(_current.Kind) || candidate.Priority >= _current.Priority))
                {
                    Show(candidate, BlobChangeKind.Update, now);
                }

                return;
            }

            if (_current == null)
            {
                _dismissAtUtc = null;
                return;
            }

            if (now - _shownAtUtc < MinVisible)
            {
                return;
            }

            if (_dismissAtUtc == null)
            {
                _dismissAtUtc = now + DismissDebounce;
                return;
            }

            if (now < _dismissAtUtc.Value)
            {
                return;
            }

            Dismiss();
        }

        private BlobState? PickCandidate()
        {
            BlobState? best = null;

            foreach (BlobState state in _active.Values)
            {
                if (best == null || state.Priority > best.Priority)
                {
                    best = state;
                }
            }

            return best;
        }

        private void Show(BlobState state, BlobChangeKind kind, DateTime now)
        {
            _current = state;
            _shownAtUtc = now;
            _dismissAtUtc = null;
            Changed?.Invoke(this, new BlobChangeEventArgs(kind, state));
        }

        private void Dismiss()
        {
            _current = null;
            _dismissAtUtc = null;
            Changed?.Invoke(this, new BlobChangeEventArgs(BlobChangeKind.Dismiss, null));
        }
    }
}
