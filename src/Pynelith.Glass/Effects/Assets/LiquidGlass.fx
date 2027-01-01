// LiquidGlass.fx — 液态玻璃（视频《我复刻了真正的液态玻璃！》六层材质）
//
// 逐层对应视频 / @myna/liquidglass 0.3.0 的 lens.ts + styles.css：
//   01 投影      : 由宿主 WPF 图层绘制（0 0 0 .5px rgba(0,0,0,.06), 0 6px 24px rgba(0,0,0,.08)）
//   02 模糊与提亮: blur(2px) saturate(1.8) brightness(1.06)；深色 saturate(1.6) brightness(0.8)
//   03 边缘折射  : offset = -n * refraction * rim * (1 - d/rim)^falloff - magnify * delta
//                  红 1+dispersion / 绿 1 / 蓝 1-dispersion（±15%）
//   04 着色      : 半透明颜色；透明度按背景 busyness 自动在 6%–22%（浅）/16%–38%（深）间变化
//   04b 染色程度 : 在保留折射/模糊/内发光/边缘亮线的前提下把玻璃压暗成黑色（0..85%）
//   05 边缘光    : 左上亮线 + 右下柔线（inset 1.5px 1.5px 1px -1px）+ 左上内发光（径向 30%）
//   05b Fresnel  : 可选边缘 Fresnel 高光（c11.x，0 = 关闭；默认关闭以保持视频原版材质）
//   06 文字着色  : 由宿主按背景平均亮度 0.47/0.53 滞回切换墨色（着色器不含文字）
//
// 编译: fxc /T ps_3_0 /E main /Fo LiquidGlass.gshader LiquidGlass.fx

float2 Resolution     : register(c0);  // 元素尺寸（物理像素）
float2 Center         : register(c1);  // 玻璃中心（元素内坐标，物理像素）
float4 Shape          : register(c2);  // x=corner(px) y=rim(px)
float4 Lens           : register(c3);  // x=refraction y=falloff z=magnify w=dispersion
float4 Filter         : register(c4);  // x=blur(px) y=saturate z=brightness w=tintAlpha
float4 TintColor      : register(c5);  // rgb=着色颜色
float2 BackdropSize   : register(c6);  // 抓屏图像尺寸
float2 BackdropOffset : register(c7);  // 元素原点在抓屏图中的偏移
float4 Rim            : register(c8);  // x=rimA y=rimB z=innerGlow(0.3*rimA)
float4 Extra          : register(c9);  // x=DPI 缩放 y=surfaceOpacity
float4 Darken         : register(c10); // x=染色程度（黑色叠加 alpha，最大 0.85）
float4 Edge           : register(c11); // x=Fresnel 边缘强度 0..1（0 = 关闭，退回视频原版材质）

sampler InputSampler : register(s0);

/// 圆角矩形有符号距离场（<=0 在内部）
float sdRoundRect(float2 p, float2 halfSize, float r)
{
    float2 q = abs(p) - halfSize + r;
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
}

/// 采样抓屏背景：coord 是元素内物理像素坐标，加抓屏偏移后映射到图像 uv。
float3 SampleBackdrop(float2 coord)
{
    float2 uv = (coord + BackdropOffset) / max(BackdropSize, float2(1.0, 1.0));
    return tex2D(InputSampler, saturate(uv)).rgb;
}

/// 5 抽头十字高斯（σ = 2px CSS），近似 CSS blur(2px)。
float3 SampleBackdropBlur(float2 coord, float sigma)
{
    float k = 1.3333 * sigma;
    float3 c0 = SampleBackdrop(coord);
    float3 c1 = SampleBackdrop(coord + float2(k, 0.0));
    float3 c2 = SampleBackdrop(coord - float2(k, 0.0));
    float3 c3 = SampleBackdrop(coord + float2(0.0, k));
    float3 c4 = SampleBackdrop(coord - float2(0.0, k));
    return c0 * 0.377 + (c1 + c2 + c3 + c4) * 0.1557;
}

/// CSS saturate() + brightness()。
float3 ApplyFilter(float3 c, float sat, float bri)
{
    float l = dot(c, float3(0.213, 0.715, 0.072));
    c = lerp(float3(l, l, l), c, sat);
    return c * bri;
}

/// 单个通道：先按该通道的色散倍率位移，再在位移后的位置取模糊样本。
float SampleChannel(float2 coord, float2 offset, float gain, float sigma, int channel)
{
    float k = 1.3333 * sigma;
    float2 o = offset * gain;
    float3 c0 = SampleBackdrop(coord + o);
    float3 c1 = SampleBackdrop(coord + o + float2(k, 0.0));
    float3 c2 = SampleBackdrop(coord + o - float2(k, 0.0));
    float3 c3 = SampleBackdrop(coord + o + float2(0.0, k));
    float3 c4 = SampleBackdrop(coord + o - float2(0.0, k));
    float3 sum = c0 * 0.377 + (c1 + c2 + c3 + c4) * 0.1557;
    return channel == 0 ? sum.r : (channel == 1 ? sum.g : sum.b);
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 coord = uv * Resolution;
    float2 local = coord - Center;

    float2 halfSize = Resolution * 0.5;
    float half = min(halfSize.x, halfSize.y);
    float r = min(max(Shape.x, 0.0), half);
    float rim = min(max(Shape.y, 0.0), half);

    float outside = sdRoundRect(local, halfSize, r);
    if (outside > 0.0)
    {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    // d = 到圆角矩形边缘的内向距离（与 lens.ts 完全一致）
    float d = max(0.0, -outside);

    // 法线：来自更圆的副本，圆角处过渡平滑（lens.ts createLensMap）
    float rn = min(max(r, rim), half);
    float ax = abs(local.x);
    float ay = abs(local.y);
    float nx0 = ax - (halfSize.x - rn);
    float ny0 = ay - (halfSize.y - rn);
    float2 n;
    if (nx0 > 0.0 && ny0 > 0.0)
    {
        float l = length(float2(nx0, ny0));
        n = float2(nx0, ny0) / max(l, 1e-6);
    }
    else if (nx0 > ny0)
    {
        n = float2(1.0, 0.0);
    }
    else
    {
        n = float2(0.0, 1.0);
    }
    n.x *= (local.x < 0.0 ? -1.0 : 1.0);
    n.y *= (local.y < 0.0 ? -1.0 : 1.0);

    // 03 边缘折射：offset = refraction * rim * (1 - d/rim)^falloff，再加中心放大
    float m = d < rim ? Lens.x * rim * pow(saturate(1.0 - d / max(rim, 0.001)), Lens.y) : 0.0;
    float2 offset = float2(-n.x * m - Lens.z * local.x, -n.y * m - Lens.z * local.y);

    // 02 模糊与提亮 + 03 色散（红 1+d，绿 1，蓝 1-d）
    float sigma = max(Filter.x, 0.0);
    float disp = Lens.w;
    float3 glass;
    if (disp < 0.001)
    {
        glass = SampleBackdropBlur(coord + offset, sigma);
    }
    else
    {
        glass.r = SampleChannel(coord, offset, 1.0 + disp, sigma, 0);
        glass.g = SampleChannel(coord, offset, 1.0, sigma, 1);
        glass.b = SampleChannel(coord, offset, 1.0 - disp, sigma, 2);
    }
    glass = ApplyFilter(glass, Filter.y, Filter.z);

    // 04 着色：半透明着色颜色，alpha 由宿主按背景 busyness 自动给出
    glass = lerp(glass, TintColor.rgb, saturate(Filter.w));

    // 04b 染色程度：在保留折射 / 模糊 / 内发光 / 边缘亮线的前提下把玻璃压向黑色（最大 85% 黑）
    glass = lerp(glass, float3(0.0, 0.0, 0.0), saturate(Darken.x));

    // 05 边缘光（内发光）：radial-gradient(at 0 0, rgba(255,255,255,0.3*rimA), transparent 55%)
    float2 cornerDist = coord;
    float farDist = length(Resolution);
    float glow = Rim.z * saturate(1.0 - length(cornerDist) / max(farDist * 0.55, 1e-3));
    glass = lerp(glass, float3(1.0, 1.0, 1.0), saturate(glow));

    // 05 边缘光（亮线）：inset 1.5px 1.5px 1px -1px（左上）与 -1.5px -1.5px 1px -1px（右下）
    float s = max(Extra.x, 0.001);           // 1 CSS px 的物理像素数
    float off = 1.5 * s;
    float spread = 1.0 * s;
    float rr = max(r + spread, 0.0);
    float2 holeHalf = halfSize + spread;
    float sigmaEdge = 0.5 * s;               // CSS blur(1px) → σ = 0.5px
    float sdTL = sdRoundRect(local - float2(off, off), holeHalf, rr);
    float sdBR = sdRoundRect(local + float2(off, off), holeHalf, rr);
    float covTL = smoothstep(-sigmaEdge, sigmaEdge, sdTL);
    float covBR = smoothstep(-sigmaEdge, sigmaEdge, sdBR);
    float rimAlpha = saturate(covTL * Rim.x + covBR * Rim.y);
    glass = lerp(glass, float3(1.0, 1.0, 1.0), rimAlpha);

    // 05b 边缘高光：移植参考动效 glass-surface 的 gleam() + glint()（JS 版 GLASS 着色器）。
    //   gleam(depth, along, scale) = 锐利主光（近法线向光、指数衰减）+ 柔和远光（8px 内二次衰减）
    //   glint(color) = 先 vivid(1.176) 提纯、再 *0.9116 + 0.1471 提亮，沿边缘朝亮线方向倒向高光色。
    // Edge.x = 0 时整段关闭（默认 0，保持视频原版材质）。
    if (Edge.x > 0.001)
    {
        float2 lightDir = float2(-0.7071, -0.7071);
        float along = dot(n, lightDir);
        float ang = degrees(acos(min(abs(along), 1.0)));
        float nearLobe = max(1.0 - ang / 80.0, 0.0);
        float farLobe = max(1.0 - ang / 52.0, 0.0);
        float depthPx = d / max(s, 1.0);
        float sharp = 1.57 * exp(-1.35 * depthPx) * clamp((1.0 - depthPx) * s + 0.5, 0.0, 1.0);
        float soft = 0.4 * pow(max(1.0 - depthPx / 8.0, 0.0), 2.6);
        float gleam = (sharp * nearLobe * (0.82 + 0.18 * nearLobe * nearLobe * nearLobe) + soft * farLobe) * Edge.x;

        float lum = dot(glass, float3(0.2126, 0.7152, 0.0722));
        float3 vivid = lerp(float3(lum, lum, lum), glass, 1.176);
        float3 glint = clamp(vivid * 0.9116 + 0.1471, 0.0, 1.0);
        glass = lerp(glass, glint, saturate(gleam));
    }

    // 抗锯齿：边界 1px 内收
    float coverage = 1.0 - smoothstep(-1.0, 0.0, outside);
    float alpha = coverage * saturate(Extra.y);
    return float4(glass * alpha, alpha);
}
