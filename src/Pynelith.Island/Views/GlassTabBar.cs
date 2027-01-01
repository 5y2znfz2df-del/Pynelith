using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Pynelith.Island.Views
{
    /// <summary>
    /// 底部液态玻璃标签栏：按 unzoid/liquid-glass（MIT License，Copyright (c) 2026 Glass HQ / unzoid /
    /// ktiays）的 GlassTabBar + lens 机器移植到 WPF：
    ///   · 悬浮胶囊玻璃条：高 62（54 段高 + 上下 4px 内边距）、左右内边距 8、每列基准宽 86（放不下时等分收缩）；
    ///   · 每个分页：28px 图标在上、10px 半粗文字在下；
    ///   · 选中项：一粒同心胶囊（列宽 + 左右各 4px），按下时"抬升成透镜"（宽高各 +16、内容放大 1.16），
    ///     可以按住拖动跨页（松手落到最近的页），拖到两端会把玻璃条拉长；
    ///   · 弹簧参数逐项照搬 constants.ts / lens.ts / press.ts / lift.ts / deform.ts（闭式解积分）。
    /// </summary>
    public sealed class GlassTabBar : Grid
    {
        #region 尺寸常量（styles.ts / lens.ts）

        /// <summary>段高（CSS --lg-segment-height: 54px）。</summary>
        private const double SegmentHeight = 54;
        /// <summary>条的上下内边距（--lg-segmented-padding: 4px）→ 总高 62。</summary>
        private const double BarPadY = 4;
        /// <summary>条的左右内边距（padding-inline: 8px）。</summary>
        private const double BarPadX = 8;
        /// <summary>每列基准宽（--lg-tab-width: 86px）。</summary>
        private const double TabWidth = 86;
        /// <summary>图标尺寸（--lg-tab-icon-size: 28px）。</summary>
        private const double IconSize = 28;
        /// <summary>标签字号（tabbar font-size: 10px）。</summary>
        private const double LabelSize = 10;
        /// <summary>每列左右各外扩 4px 作为宽松命中区（segmented.tsx：x - 4, width + 8）。</summary>
        private const double SlotGrow = 4;
        /// <summary>透镜抬升时在静止尺寸上每边多出来的量（lens.ts：outset = 16、faceHeight + 16）。</summary>
        private const double LiftGrow = 16;
        /// <summary>透镜可以溢出条外的留白（overhang）。</summary>
        private const double Room = 12;

        private const double BarHeight = SegmentHeight + BarPadY * 2;
        private const double TabGap = 1;

        /// <summary>选中强调色（--lg-selection: #0091ff）。</summary>
        private static readonly Color SelectionColor = Color.FromRgb(0x00, 0x91, 0xFF);

        #endregion

        #region 弹簧（core/spring.ts 闭式解）

        /// <summary>阻尼弹簧（闭式解，response = 无阻尼周期秒数，zeta = 阻尼比）。</summary>
        private sealed class Spr
        {
            public double Value;
            public double Velocity;
            public double Target;
            public double Response = 0.4;
            public double Zeta = 1;
            public bool Active;

            public Spr(double value = 0)
            {
                Value = value;
                Target = value;
            }
        }

        /// <summary>springTo：保留当前速度，只换目标与参数。</summary>
        private static void SpringTo(Spr s, double target, double response, double zeta, double? velocity = null)
        {
            s.Target = target;
            s.Response = response;
            s.Zeta = zeta;
            s.Active = true;
            if (velocity.HasValue)
            {
                s.Velocity = velocity.Value;
            }
        }

        /// <summary>springSet：直接落位并停住。</summary>
        private static void SpringSet(Spr s, double value)
        {
            s.Value = value;
            s.Target = value;
            s.Velocity = 0;
            s.Active = false;
        }

        /// <summary>stepSpring：闭式解推进 dt 秒（长帧不漂移、不发散）。</summary>
        private static bool StepSpring(Spr s, double dt)
        {
            if (!s.Active || dt <= 0)
            {
                return s.Active;
            }

            double x0 = s.Value - s.Target;
            double v0 = s.Velocity;
            double omega = 2 * Math.PI / Math.Max(0.001, s.Response);
            double zeta = s.Zeta;
            double offset;
            double velocity;
            if (zeta < 1)
            {
                double zw = zeta * omega;
                double wd = omega * Math.Sqrt(1 - zeta * zeta);
                double decay = Math.Exp(-zw * dt);
                double b = (v0 + zw * x0) / wd;
                double cos = Math.Cos(wd * dt);
                double sin = Math.Sin(wd * dt);
                offset = decay * (x0 * cos + b * sin);
                velocity = decay * ((b * wd - zw * x0) * cos - (x0 * wd + zw * b) * sin);
            }
            else if (Math.Abs(zeta - 1) < 1e-9)
            {
                double b = v0 + omega * x0;
                double decay = Math.Exp(-omega * dt);
                double displacement = x0 + b * dt;
                offset = displacement * decay;
                velocity = (b - omega * displacement) * decay;
            }
            else
            {
                double zw = zeta * omega;
                double root = omega * Math.Sqrt(zeta * zeta - 1);
                double r1 = -zw + root;
                double r2 = -zw - root;
                double c2 = (v0 - r1 * x0) / (r2 - r1);
                double c1 = x0 - c2;
                double e1 = Math.Exp(r1 * dt);
                double e2 = Math.Exp(r2 * dt);
                offset = c1 * e1 + c2 * e2;
                velocity = c1 * r1 * e1 + c2 * r2 * e2;
            }

            if (Math.Abs(offset) < 1e-4 && Math.Abs(velocity) < 1e-3)
            {
                s.Value = s.Target;
                s.Velocity = 0;
                s.Active = false;
            }
            else
            {
                s.Value = s.Target + offset;
                s.Velocity = velocity;
            }

            return s.Active;
        }

        private static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);

        #endregion

        #region 头部：图标与页签

        /// <summary>一页：键、标题、图标几何（28×28 坐标，描边绘制，与 SF Symbols 风格无关，自绘矢量）。</summary>
        public sealed class Tab
        {
            public string Key = string.Empty;
            public string Title = string.Empty;
            public string StrokePath = string.Empty;
            public string FillPath = string.Empty;
        }

        /// <summary>分隔线的起点等：布局缓存（lens 机器使用的 bar 局部坐标）。</summary>
        private readonly List<Tab> _items = new List<Tab>();
        private readonly Dictionary<string, Grid> _tabVisuals = new Dictionary<string, Grid>();
        private readonly Dictionary<string, ScaleTransform> _tabScales = new Dictionary<string, ScaleTransform>();
        private readonly Dictionary<string, List<FrameworkElement>> _tabInks = new Dictionary<string, List<FrameworkElement>>();

        #endregion

        #region 机器状态（lens.ts / lift.ts / press.ts / deform.ts）

        private readonly Spr _selX = new Spr();      // 选中中心 x
        private readonly Spr _selW = new Spr();      // 选中静止宽（face width）
        private readonly Spr _liftSize = new Spr();  // 抬升尺寸（expansion）
        private readonly Spr _liftMat = new Spr();   // 抬升手感进度（material）
        private readonly Spr _growth = new Spr(1);   // press：缩放
        private readonly Spr _pressX = new Spr();
        private readonly Spr _pressY = new Spr();
        private readonly Spr _strain = new Spr();
        private readonly Spr _light = new Spr();

        private int _selected;
        private int _highlighted;
        private bool _touching;
        private bool _dragged;
        private int _contactIndex = -1;
        private double _contactOriginX;
        private bool _waitingForArrival;
        private long _liftRaisedAt;
        private double _lowerAt = -1;
        private double _clock;
        private bool _animating;
        private long _lastTicks;

        // 布局（bar 局部坐标，bar = (0, 0, BarW, BarHeight)）
        private double _barW = 1;
        private bool _measured;

        public event EventHandler<string>? SelectionChanged;

        private static bool ReducedMotion => !SystemParameters.ClientAreaAnimation;

        private double SlotLeft(int i) => BarPadX + i * ((_barW - BarPadX * 2) / Math.Max(1, _items.Count)) - SlotGrow;
        private double SlotWidth => (_barW - BarPadX * 2) / Math.Max(1, _items.Count) + SlotGrow * 2;
        private double CentreOf(int index)
        {
            if (_items.Count == 0)
            {
                return _barW / 2;
            }

            int i = Math.Clamp(index, 0, _items.Count - 1);
            return SlotLeft(i) + SlotWidth / 2;
        }

        /// <summary>tabAt：committed 页优先，其次按列命中（selection.ts）。</summary>
        private int TabAt(double x)
        {
            if (_items.Count == 0)
            {
                return -1;
            }

            double cur = SlotLeft(_selected);
            if (x >= cur && x < cur + SlotWidth)
            {
                return _selected;
            }

            for (int i = 0; i < _items.Count; i++)
            {
                double l = SlotLeft(i);
                if (x >= l && x < l + SlotWidth)
                {
                    return i;
                }
            }

            return -1;
        }

        private void Travel(int index, double target, double response, double zeta, bool animate = true)
        {
            if (!animate || ReducedMotion)
            {
                SpringSet(_selX, target);
                SpringSet(_selW, SlotWidth);
                return;
            }

            if (_selX.Target != target || _selX.Active)
            {
                SpringTo(_selX, target, response, zeta);
            }

            if (Math.Abs(_selW.Target - SlotWidth) > 1e-6)
            {
                SpringTo(_selW, SlotWidth, 0.25, 1);
            }
        }

        private void LiftPress(double now)
        {
            AdvanceLift(now);
            _lowerAt = -1;
            _liftRaisedAt = (long)now;
            if (_liftSize.Target == 1)
            {
                return;
            }

            // tabBar 用 large 预设：response .25 / 阻尼比 1（无回弹），fade .4 / 1
            SpringTo(_liftSize, 1, 0.25, 1);
            SpringTo(_liftMat, 1, 0.25, 1);
        }

        private void LiftRelease(double now)
        {
            if (_liftSize.Target == 1)
            {
                _lowerAt = Math.Max(now, _liftRaisedAt + 220);
            }

            AdvanceLift(now);
        }

        private void LiftReset(bool raised)
        {
            _lowerAt = -1;
            SpringSet(_liftSize, raised ? 1 : 0);
            SpringSet(_liftMat, raised ? 1 : 0);
        }

        private void AdvanceLift(double now)
        {
            if (_lowerAt >= 0 && now >= _lowerAt)
            {
                StepLiftTo(_lowerAt);
                _lowerAt = -1;
                SpringTo(_liftSize, 0, 0.25, 1);
                SpringTo(_liftMat, 0, 0.4, 1);
            }

            StepLiftTo(now);
        }

        private void StepLiftTo(double now)
        {
            double dt = Math.Max(0, now - _clock) / 1000.0;
            StepSpring(_liftSize, dt);
            StepSpring(_liftMat, dt);
            _clock = Math.Max(_clock, now);
        }

        private bool LiftRaised => Math.Abs(_liftSize.Target - 1) < 0.5;

        private bool LiftMoving => _lowerAt >= 0 || _liftSize.Active || _liftMat.Active;

        // press.ts flexSize：随条长插值（条长远超 120，走非紧凑预设）
        private double PressScale => 1 + (16 - 12 * Clamp((Math.Min(_barW, BarHeight) - 44) / 116.0, 0, 1)) / Math.Max(1, _barW);
        private double PressThreshold => 6000 + 18000 * Clamp((Math.Min(_barW, BarHeight) - 44) / 116.0, 0, 1);

        private static double PullAmount(double p, double start, double length, double limit, double threshold)
        {
            double travel = p - start;
            double inside = Clamp(p, 0, length) - Clamp(start, 0, length);
            return Math.Sign(travel) * Math.Min(limit / Math.Max(1, length), (Math.Abs(travel) - 0.75 * Math.Abs(inside)) / threshold);
        }

        private void PressTargets(bool active, double px, double py)
        {
            double longSide = Math.Max(_barW, BarHeight);
            double springT = Clamp((longSide - 44) / 116.0, 0, 1);
            double response = active ? 0.262 + 0.052 * springT : 0.4 - 0.04 * springT;
            double zeta = active ? 0.625 : 0.375 + 0.225 * springT;
            double dx = PullAmount(px, _pressOriginX, _barW, 32, PressThreshold);
            double dy = PullAmount(py, _pressOriginY, BarHeight, 32, PressThreshold);
            SpringTo(_growth, active ? PressScale : 1, response, zeta);
            SpringTo(_pressX, dx * _barW, response, zeta);
            SpringTo(_pressY, dy * BarHeight, response, zeta);
            SpringTo(_strain, Math.Abs(dx) - Math.Abs(dy), response, zeta);
            SpringTo(_light, active ? 1 : 0, active ? 0.1 : 0.5, 1);
        }

        private double _pressOriginX;
        private double _pressOriginY;

        private void PlatterPress(double x, double y)
        {
            _pressOriginX = x;
            _pressOriginY = y;
            PressTargets(true, x, y);
        }

        private void PlatterRelease()
        {
            if (_touching)
            {
                return;
            }

            PressTargets(false, _pressOriginX, _pressOriginY);
        }

        #endregion

        #region 对外接口

        public GlassTabBar()
        {
            SnapsToDevicePixels = false;
            UseLayoutRounding = true;
            Background = Brushes.Transparent;
            ClipToBounds = false;
        }

        /// <summary>添加一个分页（图标为 28×28 描边路径，文字为标签）。</summary>
        public void AddTab(Tab tab)
        {
            _items.Add(tab);
            BuildTabVisual(tab);
            _measured = false;
            InvalidateMeasure();
        }

        public string SelectedKey
        {
            get => _selected >= 0 && _selected < _items.Count ? _items[_selected].Key : string.Empty;
            set => SetSelected(value, true);
        }

        /// <summary>选中某一页（animate=false 直接落位，用于首次打开）。</summary>
        public void SetSelected(string key, bool animate)
        {
            int index = _items.FindIndex(t => t.Key == key);
            if (index < 0 || index == _selected && _selX.Target == CentreOf(index))
            {
                if (index == _selected)
                {
                    UpdateInk();
                }

                return;
            }

            _selected = index;
            if (!_measured)
            {
                // 还没量过布局：等 Measure/Arrange 之后再落位
                UpdateInk();
                return;
            }

            Travel(index, CentreOf(index), 0.4, 0.85, animate);
            if (!animate || ReducedMotion)
            {
                _waitingForArrival = false;
                _lowerAt = -1;
                LiftReset(false);
                ApplyFrameStatic();
            }
            else
            {
                EnsureLoop();
            }

            UpdateInk();
        }

        #endregion

        #region 测量 / 排布

        private double ComputeBarWidth(double availableWidth)
        {
            double natural = _items.Count * TabWidth + BarPadX * 2;
            if (double.IsInfinity(availableWidth) || availableWidth <= 0)
            {
                return natural;
            }

            double room = Math.Max(TabWidth, availableWidth - Room * 2);
            return Math.Min(natural, room);
        }

        protected override Size MeasureOverride(Size constraint)
        {
            double width = _items.Count == 0 ? 0 : ComputeBarWidth(constraint.Width);
            var size = new Size(width + Room * 2, BarHeight + Room * 2);
            foreach (UIElement child in InternalChildren)
            {
                child.Measure(new Size(TabWidth, SegmentHeight));
            }

            return size;
        }

        protected override Size ArrangeOverride(Size arrangeSize)
        {
            double width = ComputeBarWidth(arrangeSize.Width);
            if (_items.Count == 0 || width <= 0)
            {
                return arrangeSize;
            }

            bool changed = Math.Abs(width - _barW) > 0.01 || !_measured;
            _barW = width;

            double padX = Room;
            double padY = Room;
            double colW = (_barW - BarPadX * 2) / _items.Count;
            for (int i = 0; i < _items.Count; i++)
            {
                var child = _tabVisuals[_items[i].Key];
                child.Arrange(new Rect(padX + BarPadX + i * colW, padY + BarPadY, colW, SegmentHeight));
            }

            if (changed || !_measured)
            {
                _measured = true;
                if (!_touching)
                {
                    SpringSet(_selX, CentreOf(_selected));
                    SpringSet(_selW, SlotWidth);
                }

                ApplyFrameStatic();
            }

            return arrangeSize;
        }

        #endregion

        #region 交互

        private static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

        protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseLeftButtonDown(e);
            if (_items.Count == 0 || !_measured)
            {
                return;
            }

            Point p = e.GetPosition(this);
            double x = p.X - Room;
            double y = p.Y - Room;
            int index = TabAt(x);
            if (index < 0)
            {
                return;
            }

            e.Handled = true;
            _touching = true;
            _dragged = false;
            _contactIndex = index;
            _contactOriginX = x;
            _highlighted = index;
            CaptureMouse();

            if (ReducedMotion)
            {
                return;
            }

            double now = NowMs();
            _clock = now;
            PlatterPress(x, y);
            Travel(index, CentreOf(index), 0.4, 0.85);
            LiftPress(now);
            EnsureLoop();
        }

        protected override void OnPreviewMouseMove(MouseEventArgs e)
        {
            base.OnPreviewMouseMove(e);
            if (!_touching || _contactIndex < 0)
            {
                return;
            }

            Point p = e.GetPosition(this);
            double x = p.X - Room;
            double y = p.Y - Room;
            int next = TabAt(x);
            if (next >= 0)
            {
                _highlighted = next;
            }

            if (ReducedMotion)
            {
                return;
            }

            PressTargets(true, x, y);
            double delta = x - _contactOriginX;
            if (delta == 0 && !_dragged)
            {
                return;
            }

            _dragged = true;
            double half = Math.Max(1, _selW.Target) / 2;
            double raw = CentreOf(_contactIndex) + delta;
            double target = Clamp(raw, Math.Min(half, _barW / 2), Math.Max(_barW - half, _barW / 2));
            Travel(_highlighted, target, 0.2, 0.85);
            EnsureLoop();
        }

        protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseLeftButtonUp(e);
            if (!_touching)
            {
                return;
            }

            _touching = false;
            _contactIndex = -1;
            ReleaseMouseCapture();

            int final = _highlighted;
            bool changed = final != _selected;
            _selected = final;

            if (ReducedMotion)
            {
                SpringSet(_selX, CentreOf(final));
                SpringSet(_selW, SlotWidth);
                LiftReset(false);
                ApplyFrameStatic();
            }
            else
            {
                double now = NowMs();
                PlatterRelease();
                Travel(final, CentreOf(final), 0.4, 0.85);
                _waitingForArrival = LiftRaised && Math.Abs(_selX.Value - _selX.Target) >= 8;
                if (!_waitingForArrival)
                {
                    LiftRelease(now);
                }

                EnsureLoop();
            }

            UpdateInk();
            if (changed)
            {
                SelectionChanged?.Invoke(this, _items[final].Key);
            }
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (_touching)
            {
                _touching = false;
                _contactIndex = -1;
                PlatterRelease();
                EnsureLoop();
            }
        }

        #endregion

        #region 动画循环

        private void EnsureLoop()
        {
            if (_animating)
            {
                return;
            }

            _animating = true;
            _lastTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnFrame;
        }

        private void StopLoop()
        {
            if (!_animating)
            {
                return;
            }

            _animating = false;
            CompositionTarget.Rendering -= OnFrame;
        }

        private void OnFrame(object? sender, EventArgs e)
        {
            long ticks = Stopwatch.GetTimestamp();
            double dt = Math.Clamp((ticks - _lastTicks) / (double)Stopwatch.Frequency, 0, 0.05);
            if (dt <= 0)
            {
                return;
            }

            _lastTicks = ticks;
            double now = ticks * 1000.0 / Stopwatch.Frequency;

            if (_waitingForArrival && Math.Abs(_selX.Value - _selX.Target) < 8)
            {
                _waitingForArrival = false;
                LiftRelease(now);
            }

            bool busy = false;
            busy |= StepSpring(_selX, dt);
            busy |= StepSpring(_selW, dt);
            AdvanceLift(now);
            busy |= _liftSize.Active || _liftMat.Active || _lowerAt >= 0;
            busy |= StepSpring(_growth, dt);
            busy |= StepSpring(_pressX, dt);
            busy |= StepSpring(_pressY, dt);
            busy |= StepSpring(_strain, dt);
            busy |= StepSpring(_light, dt);

            RefreshFrame();

            if (!busy && !_waitingForArrival)
            {
                StopLoop();
                ApplyFrameStatic();
            }
        }

        /// <summary>无动画（减少动态效果 / 初始化）时直接按静止态落位。</summary>
        private void ApplyFrameStatic()
        {
            if (!_measured || _items.Count == 0)
            {
                return;
            }

            SpringSet(_selX, CentreOf(_selected));
            SpringSet(_selW, SlotWidth);
            SpringSet(_growth, 1);
            SpringSet(_strain, 0);
            SpringSet(_pressX, 0);
            SpringSet(_pressY, 0);
            SpringSet(_light, 0);
            _liftSize.Value = _liftSize.Target = 0;
            _liftSize.Active = false;
            _liftMat.Value = _liftMat.Target = 0;
            _liftMat.Active = false;
            RefreshFrame();
        }

        #endregion

        #region 绘制

        private Rect _body = new Rect(0, 0, 1, BarHeight);
        private Rect _sel = new Rect(0, BarPadY, 94, SegmentHeight);
        private double _liftExpansion;
        private double _liftProgress;

        /// <summary>按机器状态算出玻璃条本体、选中胶囊 / 透镜的矩形（bar 局部坐标）。</summary>
        private void RefreshFrame()
        {
            if (_barW <= 1 || _items.Count == 0)
            {
                return;
            }

            double sx = Math.Max(0.01, _growth.Value + _strain.Value);
            double sy = Math.Max(0.01, _growth.Value - _strain.Value);
            double bw = _barW * sx;
            double bh = BarHeight * sy;
            _body = new Rect(
                _barW / 2 + _pressX.Value * sx - bw / 2,
                BarHeight / 2 + _pressY.Value * sy - bh / 2,
                bw,
                bh);

            _liftExpansion = Math.Max(0, _liftSize.Value);
            _liftProgress = Clamp(_liftMat.Value, 0, 1);

            // 参考动效：透镜位移越快横向拉得越长（上限 14px），落位收回
            double stretch = Math.Min(Math.Abs(_selX.Velocity) * 0.018, 14);
            double selW = Math.Max(8, _selW.Value + LiftGrow * _liftExpansion) * sx + stretch;
            double selH = Math.Max(8, SegmentHeight + LiftGrow * _liftExpansion) * sy;
            double cx = _body.X + _selX.Value * sx;
            double cy = _body.Y + (BarPadY + SegmentHeight / 2) * sy;
            _sel = new Rect(cx - selW / 2, cy - selH / 2, selW, selH);

            int visualIndex = _touching && _highlighted >= 0 && _highlighted < _items.Count ? _highlighted : _selected;
            string visualKey = visualIndex >= 0 && visualIndex < _items.Count ? _items[visualIndex].Key : string.Empty;
            double magnify = 1 + 0.16 * _liftExpansion;
            foreach (var pair in _tabScales)
            {
                double scale = pair.Key == visualKey ? magnify : 1;
                pair.Value.ScaleX = scale;
                pair.Value.ScaleY = scale;
            }

            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            if (!_measured || _barW <= 1 || _items.Count == 0)
            {
                return;
            }

            dc.PushTransform(new TranslateTransform(Room, Room));

            // 0) 柔和投影：三层下移的胶囊叠加（不用 Effect，避免小字被强制灰度抗锯齿）
            for (int layer = 3; layer >= 1; layer--)
            {
                var shadowRect = new Rect(_body.X, _body.Y + layer * 1.8, _body.Width, _body.Height);
                Geometry shadowGeo = Capsule(shadowRect, shadowRect.Height / 2);
                byte alpha = (byte)(layer == 3 ? 26 : (layer == 2 ? 34 : 42));
                var shadowBrush = new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0));
                shadowBrush.Freeze();
                dc.DrawGeometry(shadowBrush, null, shadowGeo);
            }

            // 1) 玻璃条主体：白色半透明渐变（深色设置窗口下=深色玻璃），圆角胶囊
            Geometry bar = Capsule(_body, _body.Height / 2);
            var bodyFill = new LinearGradientBrush(
                Color.FromArgb(0x30, 255, 255, 255),
                Color.FromArgb(0x16, 255, 255, 255),
                new Point(0, 0), new Point(0, 1));
            bodyFill.Freeze();
            dc.DrawGeometry(bodyFill, null, bar);

            // 玻璃厚度：底缘暗线
            var depth = new LinearGradientBrush(
                Color.FromArgb(0x00, 0, 0, 0),
                Color.FromArgb(0x20, 0, 0, 0),
                new Point(0, 0.45), new Point(0, 1));
            depth.Freeze();
            dc.DrawGeometry(null, new Pen(depth, 1.2), bar);

            // 边缘高光：顶部亮线 → 底部淡线
            var rim = new LinearGradientBrush(
                Color.FromArgb(0x6E, 255, 255, 255),
                Color.FromArgb(0x0F, 255, 255, 255),
                new Point(0, 0), new Point(0, 1));
            rim.Freeze();
            dc.DrawGeometry(null, new Pen(rim, 1.0), bar);

            // 2) 静止态选中胶囊 → 抬升成透镜（两者按 progress 交叉淡化）
            double pillAlpha = 1 - _liftProgress;
            if (pillAlpha > 0.002)
            {
                DrawPill(dc, _sel, pillAlpha);
            }

            if (_liftProgress >= 1.0 / 512)
            {
                DrawLens(dc, _sel, Math.Min(1, 4 * _liftProgress));
            }

            dc.Pop();
        }

        private static void DrawPill(DrawingContext dc, Rect r, double alpha)
        {
            if (r.Width <= 1 || r.Height <= 1)
            {
                return;
            }

            Geometry geo = Capsule(r, r.Height / 2);
            var fill = new LinearGradientBrush(
                Color.FromArgb((byte)Math.Round(0x36 * alpha), 255, 255, 255),
                Color.FromArgb((byte)Math.Round(0x1E * alpha), 255, 255, 255),
                new Point(0, 0), new Point(0, 1));
            fill.Freeze();
            dc.DrawGeometry(fill, null, geo);

            var edge = new LinearGradientBrush(
                Color.FromArgb((byte)Math.Round(0x78 * alpha), 255, 255, 255),
                Color.FromArgb((byte)Math.Round(0x24 * alpha), 255, 255, 255),
                new Point(0, 0), new Point(0, 1));
            edge.Freeze();
            dc.DrawGeometry(null, new Pen(edge, 1.0), geo);
        }

        private static void DrawLens(DrawingContext dc, Rect r, double alpha)
        {
            if (r.Width <= 1 || r.Height <= 1)
            {
                return;
            }

            double radius = r.Height / 2;
            Geometry geo = Capsule(r, radius);

            // 透镜面：比静止胶囊更亮、更"凸"
            var fill = new LinearGradientBrush(
                Color.FromArgb((byte)Math.Round(0x4A * alpha), 255, 255, 255),
                Color.FromArgb((byte)Math.Round(0x2A * alpha), 255, 255, 255),
                new Point(0, 0), new Point(0, 1));
            fill.Freeze();
            dc.DrawGeometry(fill, null, geo);

            // 主边缘亮线（左上最亮）
            var edge = new LinearGradientBrush(
                Color.FromArgb((byte)Math.Round(0xA0 * alpha), 255, 255, 255),
                Color.FromArgb((byte)Math.Round(0x1A * alpha), 255, 255, 255),
                new Point(0, 0), new Point(0, 1));
            edge.Freeze();
            dc.DrawGeometry(null, new Pen(edge, 1.1), geo);

            // 色散边（tab-dispersion.frag.glsl 的观感）：左暖右冷的光谱边
            var dispersion = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb((byte)Math.Round(0x66 * alpha), 255, 110, 110), 0.00),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.38),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.62),
                    new GradientStop(Color.FromArgb((byte)Math.Round(0x66 * alpha), 110, 190, 255), 1.00),
                },
                new Point(0, 0.5), new Point(1, 0.5));
            dispersion.Freeze();
            Geometry inner = Capsule(Rect.Inflate(r, -0.9, -0.9), Math.Max(1, radius - 0.9));
            dc.DrawGeometry(null, new Pen(dispersion, 1.0), inner);
        }

        /// <summary>圆角胶囊几何（radius = 高度的一半 → 全圆头）。</summary>
        private static Geometry Capsule(Rect r, double radius)
        {
            double rad = Math.Max(0, Math.Min(radius, Math.Min(r.Width, r.Height) / 2));
            var geo = new StreamGeometry();
            using (StreamGeometryContext ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(r.Left + rad, r.Top), true, true);
                ctx.LineTo(new Point(r.Right - rad, r.Top), true, false);
                ctx.ArcTo(new Point(r.Right - rad, r.Bottom), new Size(rad, rad), 0, false, SweepDirection.Clockwise, true, false);
                ctx.LineTo(new Point(r.Left + rad, r.Bottom), true, false);
                ctx.ArcTo(new Point(r.Left + rad, r.Top), new Size(rad, rad), 0, false, SweepDirection.Clockwise, true, false);
            }

            geo.Freeze();
            return geo;
        }

        #endregion

        #region 页签视觉（图标 + 文字）

        private void BuildTabVisual(Tab tab)
        {
            var inks = new List<FrameworkElement>();

            var icon = new Grid
            {
                Width = IconSize,
                Height = IconSize,
                HorizontalAlignment = HorizontalAlignment.Center,
            };

            if (!string.IsNullOrEmpty(tab.FillPath))
            {
                var path = new Path
                {
                    Data = Geometry.Parse(tab.FillPath),
                    Width = IconSize,
                    Height = IconSize,
                    Stretch = Stretch.None,
                    Fill = Brushes.White,
                    Tag = "fill",
                };
                icon.Children.Add(path);
                inks.Add(path);
            }

            if (!string.IsNullOrEmpty(tab.StrokePath))
            {
                var path = new Path
                {
                    Data = Geometry.Parse(tab.StrokePath),
                    Width = IconSize,
                    Height = IconSize,
                    Stretch = Stretch.None,
                    Stroke = Brushes.White,
                    StrokeThickness = 2.2,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Tag = "stroke",
                };
                icon.Children.Add(path);
                inks.Add(path);
            }

            var label = new TextBlock
            {
                Text = tab.Title,
                FontSize = LabelSize,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, TabGap, 0, 0),
                Tag = "text",
            };
            inks.Add(label);

            var scale = new ScaleTransform(1, 1);
            var stack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = scale,
                RenderTransformOrigin = new Point(0.5, 0.5),
                IsHitTestVisible = false,
            };
            stack.Children.Add(icon);
            stack.Children.Add(label);

            var host = new Grid { IsHitTestVisible = false };
            host.Children.Add(stack);

            _tabVisuals[tab.Key] = host;
            _tabScales[tab.Key] = scale;
            _tabInks[tab.Key] = inks;
            Children.Add(host);
            UpdateInk();
        }

        /// <summary>选中项用强调色（#0091FF），其余用白色。</summary>
        private void UpdateInk()
        {
            string selected = SelectedKey;
            var accent = new SolidColorBrush(SelectionColor);
            accent.Freeze();
            var rest = new SolidColorBrush(Color.FromArgb(0xEE, 255, 255, 255));
            rest.Freeze();

            foreach (var pair in _tabInks)
            {
                Brush ink = pair.Key == selected ? accent : rest;
                foreach (FrameworkElement shape in pair.Value)
                {
                    if (shape is TextBlock text)
                    {
                        text.Foreground = ink;
                    }
                    else if (shape is Path path)
                    {
                        string? tag = path.Tag as string;
                        if (tag == "fill")
                        {
                            path.Fill = ink;
                        }
                        else
                        {
                            path.Stroke = ink;
                        }
                    }
                }
            }
        }

        #endregion
    }

    /// <summary>
    /// 设置窗口底部导航的自绘矢量图标（28×28 描边，2.2px 圆头圆角），不引用任何 Apple 素材。
    /// </summary>
    public static class GlassTabIcons
    {
        /// <summary>按页键构造一个 Tab。</summary>
        public static GlassTabBar.Tab Create(string key, string title)
        {
            (string stroke, string fill) = key switch
            {
                "general" => (
                    "M4 9 H13.75 M20.75 9 H24 M4 19 H7.25 M14.25 19 H24 " +
                    "M13.75,9 A3.5,3.5 0 1 0 20.75,9 A3.5,3.5 0 1 0 13.75,9 " +
                    "M7.25,19 A3.5,3.5 0 1 0 14.25,19 A3.5,3.5 0 1 0 7.25,19",
                    string.Empty),
                "appearance" => (
                    "M14,4.5 A9.5,9.5 0 1 1 14,23.5 A9.5,9.5 0 1 1 14,4.5",
                    "M14,4.5 A9.5,9.5 0 0 1 14,23.5 Z"),
                "display" => (
                    "M7,5 H21 A3,3 0 0 1 24,8 V20 A3,3 0 0 1 21,23 H7 A3,3 0 0 1 4,20 V8 A3,3 0 0 1 7,5 Z M4,14 H24",
                    string.Empty),
                "size" => (
                    "M4,11 V5 A1,1 0 0 1 5,4 H11 M17,4 H23 A1,1 0 0 1 24,5 V11 " +
                    "M24,17 V23 A1,1 0 0 1 23,24 H17 M11,24 H5 A1,1 0 0 1 4,23 V17",
                    string.Empty),
                "notify" => (
                    "M14,4.5 C11,4.5 9,6.8 9,10 V15.5 L6.5,19 H21.5 L19,15.5 V10 C19,6.8 17,4.5 14,4.5 Z " +
                    "M11.3,22 A2.7,2.7 0 0 0 16.7,22",
                    string.Empty),
                "blob" => (
                    "M5.5,11.5 A5,5 0 1 1 15.5,11.5 A5,5 0 1 1 5.5,11.5 " +
                    "M12.5,16.5 A5,5 0 1 1 22.5,16.5 A5,5 0 1 1 12.5,16.5 " +
                    "M5.9,20 A3.6,3.6 0 1 1 13.1,20 A3.6,3.6 0 1 1 5.9,20",
                    string.Empty),
                "music" => (
                    "M11.5,21 V7.2 L21.5,5 V18.8",
                    "M5.6,21 A3,3 0 1 1 11.6,21 A3,3 0 1 1 5.6,21 " +
                    "M15.6,18.8 A3,3 0 1 1 21.6,18.8 A3,3 0 1 1 15.6,18.8"),
                "plugins" => (
                    "M6.5,4 H11.5 A2.5,2.5 0 0 1 14,6.5 V11.5 A2.5,2.5 0 0 1 11.5,14 H6.5 A2.5,2.5 0 0 1 4,11.5 V6.5 A2.5,2.5 0 0 1 6.5,4 Z " +
                    "M16.5,4 H21.5 A2.5,2.5 0 0 1 24,6.5 V11.5 A2.5,2.5 0 0 1 21.5,14 H16.5 A2.5,2.5 0 0 1 14,11.5 V6.5 A2.5,2.5 0 0 1 16.5,4 Z " +
                    "M6.5,14 H11.5 A2.5,2.5 0 0 1 14,16.5 V21.5 A2.5,2.5 0 0 1 11.5,24 H6.5 A2.5,2.5 0 0 1 4,21.5 V16.5 A2.5,2.5 0 0 1 6.5,14 Z " +
                    "M16.5,14 H21.5 A2.5,2.5 0 0 1 24,16.5 V21.5 A2.5,2.5 0 0 1 21.5,24 H16.5 A2.5,2.5 0 0 1 14,21.5 V16.5 A2.5,2.5 0 0 1 16.5,14 Z",
                    string.Empty),
                "siri" => (
                    "M5,12.5 V15.5 M9.5,9.5 V18.5 M14,6 V22 M18.5,9 V19 M23,12 V16",
                    string.Empty),
                _ => (string.Empty, string.Empty),
            };

            return new GlassTabBar.Tab
            {
                Key = key,
                Title = title,
                StrokePath = stroke,
                FillPath = fill,
            };
        }
    }
}
