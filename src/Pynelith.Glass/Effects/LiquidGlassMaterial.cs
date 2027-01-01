using System;
using System.Windows.Media;

namespace Pynelith.Glass.Effects
{
    /// <summary>
    /// 液态玻璃材质规范：逐项抄自视频《第4集 | 我复刻了真正的液态玻璃！》推荐的六层参数，
    /// 算法与命名对齐 @myna/liquidglass 0.3.0（lens.ts / styles.css / glass.tsx / backdrop.tsx）。
    ///
    /// 六层：01 投影 → 02 模糊与提亮 → 03 边缘折射 → 04 着色 → 05 边缘光 → 06 文字着色。
    /// 视频里深色玻璃的参数（着色 rgb(20 20 24) 16%–38%、饱和度 160%、亮度 0.8）
    /// 与库里的 CSS 变量不同，这里一律以视频为准。
    /// </summary>
    public static class LiquidGlassMaterial
    {
        // ---- 03 边缘折射 ----
        /// <summary>边宽（DIP）：44px。</summary>
        public const double Rim = 44;
        /// <summary>边缘偏移倍数：1.1 倍边宽。</summary>
        public const double Refraction = 1.1;
        /// <summary>折射衰减指数（lens.ts falloff 默认 2.6）。</summary>
        public const double Falloff = 2.6;
        /// <summary>中心放大（lens.ts magnify 默认 0.05）。</summary>
        public const double Magnify = 0.05;
        /// <summary>色散 ±15%：红 1+d，绿 1，蓝 1-d。</summary>
        public const double Dispersion = 0.15;

        // ---- 02 模糊与提亮 ----
        public const double Blur = 2;
        public const double LightSaturate = 1.8;
        public const double LightBrightness = 1.06;
        public const double DarkSaturate = 1.6;
        public const double DarkBrightness = 0.8;

        // ---- 04 着色 ----
        /// <summary>浅色玻璃：白色 6%–22%。</summary>
        public const double TintLightMin = 0.06;
        public const double TintLightMax = 0.22;
        /// <summary>深色玻璃：rgb(20 20 24) 16%–38%。</summary>
        public const double TintDarkMin = 0.16;
        public const double TintDarkMax = 0.38;
        public static readonly Color TintLightColor = Color.FromRgb(0xFF, 0xFF, 0xFF);
        public static readonly Color TintDarkColor = Color.FromRgb(0x14, 0x14, 0x18);

        /// <summary>busyness 自动加厚区间：0.04 → 0，0.30 → 1（glass.tsx read()）。</summary>
        public const double BusynessLow = 0.04;
        public const double BusynessSpan = 0.26;

        // ---- 04b 染色程度（设置页「染色程度」滑杆）----
        /// <summary>
        /// 染色程度拉满时叠在玻璃上的黑色最大比例：85% 黑，仍保留折射、模糊、内发光与边缘亮线。
        /// </summary>
        public const double DarkenMax = 0.85;

        // ---- 05 边缘光 ----
        public const double RimLightALight = 1.0;
        public const double RimLightBLight = 0.55;
        public const double RimLightADark = 0.8;
        public const double RimLightBDark = 0.32;
        /// <summary>左上内发光：rgba(255 255 255 / 0.3 * rimA)。</summary>
        public const double InnerGlowFactor = 0.3;

        // ---- 06 文字着色 ----
        /// <summary>浅色玻璃（背景亮）：深色墨，正片叠底：rgb(0 0 0 / 86%)、rgb(60 60 67 / 70%)。</summary>
        public static readonly Color InkDarkPrimary = Color.FromArgb(0xDB, 0x00, 0x00, 0x00);
        public static readonly Color InkDarkSecondary = Color.FromArgb(0xB3, 0x3C, 0x3C, 0x43);
        /// <summary>深色玻璃（背景暗）：浅色墨，叠加提亮：rgb(255 255 255 / 94%)、rgb(235 235 245 / 62%)。</summary>
        public static readonly Color InkLightPrimary = Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF);
        public static readonly Color InkLightSecondary = Color.FromArgb(0x9E, 0xEB, 0xEB, 0xF5);

        /// <summary>背景平均亮度低于 0.47 → 切到深色玻璃（浅色墨）；高于 0.53 → 切回浅色玻璃。</summary>
        public const double InkSwitchToLightBelow = 0.47;
        public const double InkSwitchToDarkAbove = 0.53;

        // ---- 01 投影 ----
        /// <summary>0 0 0 0.5px rgba(0, 0, 0, 0.06) 的描边与 0 6px 24px rgba(0, 0, 0, 0.08) 的投影。</summary>
        public static readonly Color HairlineColor = Color.FromArgb(0x0F, 0x00, 0x00, 0x00);
        public const double HairlineThickness = 0.5;
        public const double ShadowOpacity = 0.08;
        public const double ShadowBlur = 24;
        public const double ShadowDepth = 6;

        /// <summary>按背景 busyness 计算自动着色透明度（glass.tsx：0.06 + 0.16 * clamp((busyness-0.04)/0.26, 0, 1)）。</summary>
        public static double AutoTint(double busyness, bool darkGlass)
        {
            double t = Math.Clamp((busyness - BusynessLow) / BusynessSpan, 0, 1);
            return darkGlass
                ? TintDarkMin + (TintDarkMax - TintDarkMin) * t
                : TintLightMin + (TintLightMax - TintLightMin) * t;
        }

        /// <summary>
        /// 采样背景的平均亮度与离散度（backdrop.tsx measure() 的一致实现）：
        /// 均匀抽稀到约 3000 点，l = (0.2126 R + 0.7152 G + 0.0722 B) / 255。
        /// </summary>
        /// <param name="bgra">BGRA32 像素缓冲。</param>
        public static (double Luminance, double Busyness) Measure(
            byte[] bgra, int stride, int width, int height, int x, int y, int w, int h)
        {
            if (bgra == null || width <= 0 || height <= 0 || w <= 0 || h <= 0)
            {
                return (0, 0);
            }

            int x0 = Math.Clamp(x, 0, width - 1);
            int y0 = Math.Clamp(y, 0, height - 1);
            int x1 = Math.Clamp(x + w, x0 + 1, width);
            int y1 = Math.Clamp(y + h, y0 + 1, height);
            int rw = x1 - x0;
            int rh = y1 - y0;

            int step = Math.Max(1, (int)Math.Floor(Math.Sqrt(rw * rh / 3000.0)));
            int n = 0;
            double sum = 0;
            double sum2 = 0;

            for (int py = y0; py < y1; py += step)
            {
                int row = py * stride;
                for (int px = x0; px < x1; px += step)
                {
                    int i = row + px * 4;
                    if (i + 2 >= bgra.Length)
                    {
                        continue;
                    }

                    double l = (0.2126 * bgra[i + 2] + 0.7152 * bgra[i + 1] + 0.0722 * bgra[i]) / 255.0;
                    sum += l;
                    sum2 += l * l;
                    n++;
                }
            }

            if (n == 0)
            {
                return (0, 0);
            }

            double luminance = sum / n;
            double busyness = Math.Sqrt(Math.Max(0, sum2 / n - luminance * luminance));
            return (luminance, busyness);
        }
    }
}
