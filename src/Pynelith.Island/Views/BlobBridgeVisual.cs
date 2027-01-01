using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Pynelith.Island.Services.Blob;

namespace Pynelith.Island.Views
{
    /// <summary>液态几何的纯函数：锚点求解与断开波纹。</summary>
    internal static class BlobBridgeGeometry
    {
        /// <summary>
        /// 求主岛边缘上离小球最近的锚点，以及「从锚点指向小球」的单位方向。
        /// 小球被判定在胶囊矩形外侧（左 / 右 / 上 / 下）时返回 true。
        /// </summary>
        public static bool TryResolveAnchor(Rect island, Point ball, out Point source, out Vector direction)
        {
            source = default;
            direction = default;

            if (island.Width <= 0 || island.Height <= 0)
            {
                return false;
            }

            const double eps = 0.5;
            if (ball.X > island.Right + eps)
            {
                source = new Point(island.Right, Clamp(ball.Y, island.Top, island.Bottom));
            }
            else if (ball.X < island.Left - eps)
            {
                source = new Point(island.Left, Clamp(ball.Y, island.Top, island.Bottom));
            }
            else if (ball.Y < island.Top - eps)
            {
                source = new Point(Clamp(ball.X, island.Left, island.Right), island.Top);
            }
            else if (ball.Y > island.Bottom + eps)
            {
                source = new Point(Clamp(ball.X, island.Left, island.Right), island.Bottom);
            }
            else
            {
                return false;
            }

            Vector vector = ball - source;
            if (vector.Length < 0.001)
            {
                return false;
            }

            vector.Normalize();
            direction = vector;
            return true;
        }

        /// <summary>断开后从锚点向外扩散的半圆波纹。</summary>
        public static Geometry? BuildRipple(Rect island, Point ball, double radius)
        {
            if (radius <= 0.5 || !TryResolveAnchor(island, ball, out Point source, out Vector direction))
            {
                return null;
            }

            double angle = Math.Atan2(direction.Y, direction.X);
            double startAngle = angle - Math.PI / 2;
            double endAngle = angle + Math.PI / 2;

            Point start = source + new Vector(Math.Cos(startAngle), Math.Sin(startAngle)) * radius;
            Point end = source + new Vector(Math.Cos(endAngle), Math.Sin(endAngle)) * radius;

            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(start, false, false);
                context.ArcTo(end, new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            }

            geometry.Freeze();
            return geometry;
        }

        private static double Clamp(double value, double min, double max)
            => value < min ? min : value > max ? max : value;
    }

    /// <summary>
    /// 融球（metaball）等值面。
    ///
    /// 用的是视频里「距离场 + 平滑最小值」那一套：
    /// 胶囊和小球各有一个有符号距离场，两者用 smin(a, b, k) 揉在一起，
    /// 再取 d = 0 的等值线。k 就是视频里的融合范围——调大隔老远就互相吸，
    /// 调小一碰才连上。两团靠近时轮廓自动长出凹陷的颈，拉开到 k/2 之外
    /// 颈部自然掐断。
    ///
    /// 等值线用网格 marching squares 提取成闭合多边形，再挖掉主岛胶囊——
    /// 主岛已经由 XAML 画好了，这里只保留露在岛外的液体。
    /// </summary>
    internal static class BlobMetaball
    {
        /// <summary>网格单边最大采样数。球半径 11 时约 0.7px 一格，轮廓已足够平滑。</summary>
        private const int MaxGrid = 120;

        /// <summary>网格最小格宽，避免小球把网格切得过密。</summary>
        private const double MinCell = 0.75;

        // 融球逐帧重绘，中间结果按线程复用，避免每帧 new 一堆数组/字典造成 GC 抖动。
        [ThreadStatic] private static double[]? _fieldBuffer;
        [ThreadStatic] private static int[]? _linkABuffer;
        [ThreadStatic] private static int[]? _linkBBuffer;
        [ThreadStatic] private static bool[]? _visitedBuffer;
        [ThreadStatic] private static List<Point>? _loopBuffer;

        private static T[] Ensure<T>(ref T[]? buffer, int length)
        {
            if (buffer == null || buffer.Length < length)
            {
                buffer = new T[length];
            }

            return buffer;
        }

        /// <summary>
        /// 计算融球剪影。<paramref name="strength"/> 从 1 收到 0 时融合范围收窄，
        /// 颈部随之变细并掐断。返回 null 表示小球太小或还没长出来，调用方不必绘制。
        /// <paramref name="rim"/> 只包含露在岛外的那段轮廓，用来描玻璃受光的亮边。
        /// </summary>
        public static Geometry? Build(
            Rect island, Point ball, double ballRadius, double strength, out Geometry? rim)
        {
            rim = null;

            if (ballRadius <= 0.2 || strength <= 0.02 || island.Width <= 1 || island.Height <= 1)
            {
                return null;
            }

            double attach = Math.Clamp(strength, 0, 1);
            double ballR = ballRadius;
            double corner = Math.Min(island.Width, island.Height) * 0.5;

            // 融合范围 k：两个距离场在这个宽度内互相“吸”在一起。
            // 视频里的滑块就是这个 k——调大隔老远就互相吸，调小一碰就分开。
            // 取 0.8R 时小球基本保持原样、接触处只长出一圈凹颈；
            // 两团表面间隙超过 k/2（约 0.4R）才会真正断开。
            double k = ballR * (0.16 + 0.64 * attach);

            // 采样区域要盖住整个等值面：smin 最多把表面向外顶出 k/4，
            // 只按「胶囊 + 小球」的包围盒留 2px 会把顶出来的部分切掉，等值线就成了开口的。
            double pad = k * 0.25 + 2.0;
            double boxLeft = Math.Min(island.Left, ball.X - ballR) - pad;
            double boxRight = Math.Max(island.Right, ball.X + ballR) + pad;
            double boxTop = Math.Min(island.Top, ball.Y - ballR) - pad;
            double boxBottom = Math.Max(island.Bottom, ball.Y + ballR) + pad;

            double width = boxRight - boxLeft;
            double height = boxBottom - boxTop;
            if (width <= 1 || height <= 1)
            {
                return null;
            }

            double cell = Math.Max(MinCell, Math.Max(width, height) / MaxGrid);
            int cols = Math.Max(2, (int)Math.Ceiling(width / cell));
            int rows = Math.Max(2, (int)Math.Ceiling(height / cell));

            double cellWidth = width / cols;
            double cellHeight = height / rows;

            int stride = cols + 1;
            double[] field = Ensure(ref _fieldBuffer, stride * (rows + 1));
            double centerX = island.Left + island.Width * 0.5;
            double centerY = island.Top + island.Height * 0.5;
            double halfX = island.Width * 0.5 - corner;
            double halfY = island.Height * 0.5 - corner;

            for (int j = 0; j <= rows; j++)
            {
                double y = boxTop + j * cellHeight;
                int offset = j * stride;

                for (int i = 0; i <= cols; i++)
                {
                    double x = boxLeft + i * cellWidth;

                    // 胶囊（圆角矩形）的有符号距离：负数在内部
                    double qx = Math.Abs(x - centerX) - halfX;
                    double qy = Math.Abs(y - centerY) - halfY;
                    double outX = Math.Max(qx, 0);
                    double outY = Math.Max(qy, 0);
                    double islandDistance = Math.Sqrt(outX * outX + outY * outY)
                                            + Math.Min(Math.Max(qx, qy), 0) - corner;

                    double bx = x - ball.X;
                    double by = y - ball.Y;
                    double ballDistance = Math.Sqrt(bx * bx + by * by) - ballR;

                    // 平滑最小值：两个距离场在这里融合成一体，等值线自动长出凹陷的颈
                    double h = Math.Clamp(0.5 + 0.5 * (ballDistance - islandDistance) / k, 0, 1);
                    field[offset + i] = ballDistance * (1 - h) + islandDistance * h - k * h * (1 - h);
                }
            }

            // 每条网格边一个编号：先水平边（(rows + 1) 行），再垂直边。
            // 邻接关系直接存两个 int 数组（每条边最多连 2 条），不走字典，避免逐帧分配与哈希。
            int horizontalCount = (rows + 1) * cols;
            int verticalBase = horizontalCount;
            int edgeCount = horizontalCount + rows * (cols + 1);

            int[] linkA = Ensure(ref _linkABuffer, edgeCount);
            int[] linkB = Ensure(ref _linkBBuffer, edgeCount);
            bool[] visited = Ensure(ref _visitedBuffer, edgeCount);
            Array.Fill(linkA, -1, 0, edgeCount);
            Array.Fill(linkB, -1, 0, edgeCount);
            Array.Clear(visited, 0, edgeCount);

            int HorizontalId(int row, int col) => row * cols + col;

            int VerticalId(int row, int col) => verticalBase + row * (cols + 1) + col;

            // 每条边的零等值点：遍历时只取一次，直接算，不缓存。
            Point EdgePoint(int id)
            {
                if (id < verticalBase)
                {
                    int row = id / cols;
                    int col = id % cols;
                    double t = Interpolate(field[row * stride + col], field[row * stride + col + 1]);
                    return new Point(boxLeft + (col + t) * cellWidth, boxTop + row * cellHeight);
                }
                else
                {
                    int index = id - verticalBase;
                    int row = index / (cols + 1);
                    int col = index % (cols + 1);
                    double t = Interpolate(field[row * stride + col], field[(row + 1) * stride + col]);
                    return new Point(boxLeft + col * cellWidth, boxTop + (row + t) * cellHeight);
                }
            }

            void Link(int a, int b)
            {
                if (linkA[a] < 0)
                {
                    linkA[a] = b;
                }
                else
                {
                    linkB[a] = b;
                }

                if (linkA[b] < 0)
                {
                    linkA[b] = a;
                }
                else
                {
                    linkB[b] = a;
                }
            }

            for (int j = 0; j < rows; j++)
            {
                for (int i = 0; i < cols; i++)
                {
                    double v0 = field[j * stride + i];
                    double v1 = field[j * stride + i + 1];
                    double v2 = field[(j + 1) * stride + i + 1];
                    double v3 = field[(j + 1) * stride + i];

                    int code = (v0 < 0 ? 1 : 0)
                               | (v1 < 0 ? 2 : 0)
                               | (v2 < 0 ? 4 : 0)
                               | (v3 < 0 ? 8 : 0);

                    if (code == 0 || code == 15)
                    {
                        continue;
                    }

                    int bottom = HorizontalId(j, i);
                    int right = VerticalId(j, i + 1);
                    int topEdge = HorizontalId(j + 1, i);
                    int left = VerticalId(j, i);
                    bool centerInside = (v0 + v1 + v2 + v3) * 0.25 < 0;

                    switch (code)
                    {
                        case 1:
                            Link(left, bottom);
                            break;
                        case 2:
                            Link(bottom, right);
                            break;
                        case 3:
                            Link(left, right);
                            break;
                        case 4:
                            Link(right, topEdge);
                            break;
                        case 5:
                            if (centerInside)
                            {
                                Link(bottom, right);
                                Link(topEdge, left);
                            }
                            else
                            {
                                Link(left, bottom);
                                Link(right, topEdge);
                            }

                            break;
                        case 6:
                            Link(bottom, topEdge);
                            break;
                        case 7:
                            Link(left, topEdge);
                            break;
                        case 8:
                            Link(topEdge, left);
                            break;
                        case 9:
                            Link(bottom, topEdge);
                            break;
                        case 10:
                            if (centerInside)
                            {
                                Link(left, bottom);
                                Link(right, topEdge);
                            }
                            else
                            {
                                Link(bottom, right);
                                Link(topEdge, left);
                            }

                            break;
                        case 11:
                            Link(right, topEdge);
                            break;
                        case 12:
                            Link(right, left);
                            break;
                        case 13:
                            Link(bottom, right);
                            break;
                        case 14:
                            Link(left, bottom);
                            break;
                    }
                }
            }

            var geometry = new StreamGeometry { FillRule = FillRule.EvenOdd };
            var rimGeometry = new StreamGeometry();
            bool hasFigure = false;
            bool hasRim = false;

            List<Point> loop = _loopBuffer ??= new List<Point>(64);

            using (StreamGeometryContext context = geometry.Open())
            using (StreamGeometryContext rimContext = rimGeometry.Open())
            {
                for (int start = 0; start < edgeCount; start++)
                {
                    if (linkA[start] < 0 || visited[start])
                    {
                        continue;
                    }

                    loop.Clear();
                    int current = start;
                    int previous = -1;

                    while (current >= 0 && !visited[current])
                    {
                        visited[current] = true;
                        loop.Add(EdgePoint(current));

                        int next = linkA[current] != previous ? linkA[current] : linkB[current];
                        if (next < 0 || next == start)
                        {
                            break;
                        }

                        previous = current;
                        current = next;
                    }

                    if (loop.Count < 3)
                    {
                        continue;
                    }

                    context.BeginFigure(loop[0], true, true);
                    context.PolyLineTo(loop, true, false);
                    hasFigure = true;

                    hasRim |= AppendRim(rimContext, loop, island);
                }

                if (!hasFigure)
                {
                    return null;
                }

                // 主岛已经由 XAML 绘制，这里把胶囊区域当成“孔”挖掉，只保留露在岛外的液体。
                // 用 EvenOdd 填充规则代替 CombinedGeometry，省掉逐帧一次几何布尔运算。
                AppendCapsuleHole(context, island);
            }

            geometry.Freeze();
            if (hasRim)
            {
                rimGeometry.Freeze();
                rim = rimGeometry;
            }

            return geometry;
        }

        /// <summary>
        /// 从闭合等值线里挑出露在岛外的连续段，写成开放折线（不闭合），
        /// 供外框用亮边描一遍。贴着主岛平边爬行的细薄液体会被跳过，
        /// 否则会在主岛自身的高光上再叠一条线。
        /// </summary>
        private static bool AppendRim(
            StreamGeometryContext context, List<Point> loop, Rect island)
        {
            // 与挖孔外扩量一致：小于这个距离的段落都会被 EvenOdd 的孔盖住。
            const double threshold = 0.6;

            double corner = Math.Min(island.Width, island.Height) * 0.5;
            double centerX = island.Left + island.Width * 0.5;
            double centerY = island.Top + island.Height * 0.5;
            double halfX = island.Width * 0.5 - corner;
            double halfY = island.Height * 0.5 - corner;

            bool any = false;
            bool open = false;
            int count = loop.Count;

            for (int i = 0; i < count; i++)
            {
                Point a = loop[i];
                Point b = loop[(i + 1) % count];

                double qx = Math.Abs(a.X - centerX) - halfX;
                double qy = Math.Abs(a.Y - centerY) - halfY;
                double outX = Math.Max(qx, 0);
                double outY = Math.Max(qy, 0);
                double da = Math.Sqrt(outX * outX + outY * outY)
                            + Math.Min(Math.Max(qx, qy), 0) - corner;

                qx = Math.Abs(b.X - centerX) - halfX;
                qy = Math.Abs(b.Y - centerY) - halfY;
                outX = Math.Max(qx, 0);
                outY = Math.Max(qy, 0);
                double db = Math.Sqrt(outX * outX + outY * outY)
                            + Math.Min(Math.Max(qx, qy), 0) - corner;

                if (da > threshold && db > threshold)
                {
                    if (!open)
                    {
                        context.BeginFigure(a, false, false);
                        open = true;
                    }

                    context.LineTo(b, true, false);
                    any = true;
                }
                else
                {
                    open = false;
                }
            }

            return any;
        }

        /// <summary>
        /// 追加一个圆角矩形“孔”，配合 EvenOdd 填充规则把主岛盖住的部分挖掉。
        /// 外扩 0.55px：smin 会让液体在主岛平边外爬出极薄一层，不挖干净会留下一条细边。
        /// </summary>
        private static void AppendCapsuleHole(StreamGeometryContext context, Rect island)
        {
            const double bleed = 0.55;
            Rect cut = Rect.Inflate(island, bleed, bleed);
            double radius = Math.Min(cut.Width, cut.Height) * 0.5;
            double left = cut.Left;
            double top = cut.Top;
            double right = cut.Right;
            double bottom = cut.Bottom;

            context.BeginFigure(new Point(left + radius, top), true, true);
            context.LineTo(new Point(right - radius, top), true, false);
            context.ArcTo(new Point(right, top + radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            context.LineTo(new Point(right, bottom - radius), true, false);
            context.ArcTo(new Point(right - radius, bottom), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            context.LineTo(new Point(left + radius, bottom), true, false);
            context.ArcTo(new Point(left, bottom - radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            context.LineTo(new Point(left, top + radius), true, false);
            context.ArcTo(new Point(left + radius, top), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
        }

        /// <summary>在 0..1 之间求零等值点的位置（from、to 是两端点的场值）。</summary>
        private static double Interpolate(double from, double to)
        {
            double delta = to - from;
            if (Math.Abs(delta) < 1e-9)
            {
                return 0.5;
            }

            // 解 from + t * delta = 0 得 t = -from / delta
            return Math.Clamp(-from / delta, 0, 1);
        }
    }

    /// <summary>
    /// 液态桥接层：现在只负责小球与主岛分离后的外扩波纹。
    /// 液体轮廓本身由 <see cref="BlobMetaball"/> 画在小球层上，
    /// 这样整团液体共享同一份渐变色，不会出现两层颜色拼接的接缝。
    /// </summary>
    public sealed class BlobBridgeVisual : FrameworkElement
    {
        /// <summary>胶囊当前边界（元素内部坐标）。</summary>
        public Rect IslandRect { get; set; }

        /// <summary>小球圆心。</summary>
        public Point BallCenter { get; set; }

        /// <summary>小球半径。</summary>
        public double BallRadius { get; set; }

        /// <summary>断开波纹进度 0..1，0 或 1 表示不画。</summary>
        public double Ripple { get; set; }

        public BlobTone Tone { get; set; } = BlobTone.Blue;

        protected override void OnRender(DrawingContext dc)
        {
            if (Ripple <= 0.001 || Ripple >= 0.999)
            {
                return;
            }

            double radius = BallRadius * (0.5 + Ripple * 1.8);
            Geometry? ripple = BlobBridgeGeometry.BuildRipple(IslandRect, BallCenter, radius);
            if (ripple == null)
            {
                return;
            }

            Color color = BlobPalette.WithAlpha(BlobPalette.ToneColor(Tone), (1 - Ripple) * 0.55);
            var pen = new Pen(new SolidColorBrush(color), 1.4);
            pen.Freeze();
            dc.DrawGeometry(null, pen, ripple);
        }
    }
}
