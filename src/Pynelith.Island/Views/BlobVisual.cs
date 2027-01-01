using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Pynelith.Glass.Effects;
using Pynelith.Island.Services.Blob;

namespace Pynelith.Island.Views
{
    /// <summary>融球配色：把状态枚举翻译成具体颜色，供小球与桥接共用。</summary>
    internal static class BlobPalette
    {
        // 取色对齐 iOS 系统指示色（浅色模式）：
        // 橙 = 麦克风，绿 = 摄像头，红 = 录屏，蓝 = 传输，紫 = 专注。
        private static readonly Dictionary<BlobTone, Color> Colors = new Dictionary<BlobTone, Color>
        {
            [BlobTone.Red] = Color.FromRgb(0xFF, 0x3B, 0x30),
            [BlobTone.Amber] = Color.FromRgb(0xFF, 0x95, 0x00),
            [BlobTone.Yellow] = Color.FromRgb(0xFF, 0xD6, 0x0A),
            [BlobTone.Blue] = Color.FromRgb(0x00, 0x7A, 0xFF),
            [BlobTone.Violet] = Color.FromRgb(0xAF, 0x52, 0xDE),
            [BlobTone.Green] = Color.FromRgb(0x34, 0xC7, 0x59),
            [BlobTone.Critical] = Color.FromRgb(0xFF, 0x3B, 0x30),
        };

        public static Color ToneColor(BlobTone tone)
            => Colors.TryGetValue(tone, out Color color) ? color : Colors[BlobTone.Blue];

        /// <summary>按比例混合两种颜色（t=0 取 a，t=1 取 b）。</summary>
        public static Color Blend(Color a, Color b, double t)
        {
            t = Math.Clamp(t, 0, 1);
            return Color.FromArgb(
                (byte)Math.Round(a.A + (b.A - a.A) * t),
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        public static Color WithAlpha(Color color, double alpha)
            => Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B);
    }

    /// <summary>
    /// 融球小球：视频六层材质里的「玻璃珠」——深色玻璃着色 rgb(20 20 24) + 左上内发光 +
    /// 左上亮 / 右下柔的边缘光 + 6px/24px 的 8% 黑投影，中心一颗会呼吸的状态色圆点。
    ///
    /// 之所以不用 <c>LiquidGlassSurface</c>：小球只有 20px 左右，真实抓屏采样没有收益，
    /// 反而多一个采样面会干扰主岛的玻璃合成。这里用冻结画刷绘制，逐帧只改坐标，开销极低。
    /// </summary>
    public sealed class BlobVisual : FrameworkElement
    {
        public BlobVisual()
        {
            // 01 投影：0 6px 24px rgba(0, 0, 0, 8%)
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = LiquidGlassMaterial.ShadowBlur,
                ShadowDepth = LiquidGlassMaterial.ShadowDepth,
                Direction = 270,
                Opacity = LiquidGlassMaterial.ShadowOpacity,
                RenderingBias = RenderingBias.Performance,
            };
        }

        private static readonly Dictionary<BlobTone, Brush> DotBrushes = new Dictionary<BlobTone, Brush>();
        private static readonly Dictionary<BlobTone, Brush> DotGlowBrushes = new Dictionary<BlobTone, Brush>();
        private static readonly Dictionary<BlobTone, Brush> GlowBrushes = new Dictionary<BlobTone, Brush>();

        /// <summary>液态主体：上缘略亮、下缘沉下去，模拟液体自身的厚度。</summary>
        private static readonly Brush BodyBrush = CreateBodyBrush();

        /// <summary>玻璃边：只在左上受光，向右下迅速衰减。</summary>
        private static readonly Pen RimPen = CreateRimPen();

        private static readonly Brush DotSpecular = CreateDotSpecular();

        /// <summary>小球圆心（元素内部坐标）。</summary>
        public Point Center { get; set; }

        /// <summary>小球本体半径（DIP）。</summary>
        public double Radius { get; set; }

        /// <summary>外发光强度 0..1。</summary>
        public double Glow { get; set; } = 1;

        /// <summary>状态圆点不透明度 0..1（录屏时用来做闪烁）。</summary>
        public double DotOpacity { get; set; } = 1;

        /// <summary>状态圆点呼吸相位 0..1，驱动圆点大小轻微起伏。</summary>
        public double Pulse { get; set; } = 0.5;

        /// <summary>状态色。</summary>
        public BlobTone Tone { get; set; } = BlobTone.Blue;

        /// <summary>主岛胶囊所在矩形（BlobLayer 坐标），只在计算融球轮廓时使用。</summary>
        public Rect IslandRect { get; set; }

        /// <summary>与主岛的融合强度 0..1；大于 0 时轮廓改为标量场等值面。</summary>
        public double Attach { get; set; }

        protected override void OnRender(DrawingContext dc)
        {
            if (Radius <= 0.2)
            {
                return;
            }

            bool touching = Attach > 0.02 && IslandRect.Width > 1 && IslandRect.Height > 1;
            double edge = touching ? SignedDistance(Center) : double.MaxValue;

            Geometry? merged = null;
            Geometry? rim = null;
            if (touching)
            {
                merged = BlobMetaball.Build(IslandRect, Center, Radius, Attach, out rim);
            }

            // 极淡的状态色外发光：深色桌面上靠亮边，浅色桌面上靠这层halo把珠子托出来。
            if (edge > Radius * 0.05 && Glow > 0.01)
            {
                double glowRadius = Radius * 1.7;
                dc.PushOpacity(Math.Clamp(Glow, 0, 1));
                dc.DrawEllipse(GetGlowBrush(Tone), null, Center, glowRadius, glowRadius);
                dc.Pop();
            }

            if (merged != null)
            {
                dc.DrawGeometry(BodyBrush, null, merged);

                // 只描岛外那段轮廓：凹颈处的亮边就是视频里的液面张力线
                if (rim != null)
                {
                    dc.DrawGeometry(null, RimPen, rim);
                }
            }
            else
            {
                dc.DrawEllipse(BodyBrush, null, Center, Radius, Radius);
                double strokeRadius = Radius - RimPen.Thickness * 0.5;
                if (strokeRadius > 0)
                {
                    dc.DrawEllipse(null, RimPen, Center, strokeRadius, strokeRadius);
                }
            }

            // 珠子半埋在胶囊里时，圆点会悬在岛面上，按探出程度淡出
            double emerge = Math.Clamp(edge / (Radius * 0.8), 0, 1);
            if (emerge <= 0.01)
            {
                return;
            }

            dc.PushOpacity(emerge);
            dc.PushOpacity(Math.Clamp(DotOpacity, 0, 1));

            // 视频里圆点约占珠子直径 27%，带上一点点光晕就够了，太大会变成一颗灯泡
            double dot = Radius * (0.24 + 0.05 * Math.Clamp(Pulse, 0, 1));
            dc.DrawEllipse(GetDotGlowBrush(Tone), null, Center, dot * 1.9, dot * 1.9);
            dc.DrawEllipse(GetDotBrush(Tone), null, Center, dot, dot);

            // 圆点左上一点高光，让它看起来是颗有体积的小球而不是色块
            dc.DrawEllipse(DotSpecular, null,
                new Point(Center.X - dot * 0.3, Center.Y - dot * 0.34), dot * 0.44, dot * 0.44);

            dc.Pop();
            dc.Pop();
        }

        /// <summary>圆心到胶囊边界的距离（负数在主岛内部）。</summary>
        private double SignedDistance(Point point)
        {
            double corner = Math.Min(IslandRect.Width, IslandRect.Height) * 0.5;
            double qx = Math.Abs(point.X - (IslandRect.Left + IslandRect.Width * 0.5))
                        - (IslandRect.Width * 0.5 - corner);
            double qy = Math.Abs(point.Y - (IslandRect.Top + IslandRect.Height * 0.5))
                        - (IslandRect.Height * 0.5 - corner);
            double outX = Math.Max(qx, 0);
            double outY = Math.Max(qy, 0);
            return Math.Sqrt(outX * outX + outY * outY) + Math.Min(Math.Max(qx, qy), 0) - corner;
        }

        private static Brush CreateBodyBrush()
        {
            // 04 着色：深色玻璃 rgb(20 20 24) 16%–38% 区间取上限并加不透明度保证小珠可读；
            // 05 边缘光：左上内发光 rgba(255 255 255, 0.3 × rimA=0.8)。
            Color tint = LiquidGlassMaterial.TintDarkColor;
            Color baseColor = Color.FromArgb(0xE6, tint.R, tint.G, tint.B);
            double glow = LiquidGlassMaterial.InnerGlowFactor * LiquidGlassMaterial.RimLightADark;
            Color topColor = BlobPalette.Blend(baseColor, Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF), glow);

            var brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                Center = new Point(0.36, 0.24),
                GradientOrigin = new Point(0.36, 0.24),
            };
            brush.GradientStops.Add(new GradientStop(topColor, 0));
            brush.GradientStops.Add(new GradientStop(baseColor, 0.55));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xE6, 0x06, 0x06, 0x08), 1));
            brush.Freeze();
            return brush;
        }

        private static Pen CreateRimPen()
        {
            // 05 边缘光：左上亮线 rimA=0.8，右下柔线 rimB=0.32。
            var brush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                StartPoint = new Point(0.12, 0),
                EndPoint = new Point(0.88, 1),
            };
            byte rimA = (byte)Math.Round(255 * LiquidGlassMaterial.RimLightADark);
            byte rimB = (byte)Math.Round(255 * LiquidGlassMaterial.RimLightBDark);
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(rimA, 0xFF, 0xFF, 0xFF), 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(rimB / 2), 0xFF, 0xFF, 0xFF), 0.42));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(rimB, 0xFF, 0xFF, 0xFF), 0.72));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1));
            brush.Freeze();

            var pen = new Pen(brush, 1.35)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            return pen;
        }

        private static Brush CreateDotSpecular()
        {
            var brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF), 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1));
            brush.Freeze();
            return brush;
        }

        private static Brush GetDotBrush(BlobTone tone)
        {
            if (DotBrushes.TryGetValue(tone, out Brush? cached))
            {
                return cached;
            }

            var brush = new SolidColorBrush(BlobPalette.ToneColor(tone));
            brush.Freeze();
            DotBrushes[tone] = brush;
            return brush;
        }

        private static Brush GetDotGlowBrush(BlobTone tone)
        {
            if (DotGlowBrushes.TryGetValue(tone, out Brush? cached))
            {
                return cached;
            }

            Color color = BlobPalette.ToneColor(tone);
            var brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
            };
            brush.GradientStops.Add(new GradientStop(BlobPalette.WithAlpha(color, 0.30), 0));
            brush.GradientStops.Add(new GradientStop(BlobPalette.WithAlpha(color, 0.10), 0.45));
            brush.GradientStops.Add(new GradientStop(BlobPalette.WithAlpha(color, 0), 1));
            brush.Freeze();
            DotGlowBrushes[tone] = brush;
            return brush;
        }

        private static Brush GetGlowBrush(BlobTone tone)
        {
            if (GlowBrushes.TryGetValue(tone, out Brush? cached))
            {
                return cached;
            }

            Color color = BlobPalette.ToneColor(tone);
            var brush = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
            };
            brush.GradientStops.Add(new GradientStop(BlobPalette.WithAlpha(color, 0.16), 0));
            brush.GradientStops.Add(new GradientStop(BlobPalette.WithAlpha(color, 0.05), 0.62));
            brush.GradientStops.Add(new GradientStop(BlobPalette.WithAlpha(color, 0), 1));
            brush.Freeze();
            GlowBrushes[tone] = brush;
            return brush;
        }
    }
}
