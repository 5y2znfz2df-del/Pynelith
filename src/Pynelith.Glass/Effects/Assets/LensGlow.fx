// LensGlow.fx —— Siri 液态玻璃透镜（视频六层材质 + 原有 Siri 色散光带）
//
// 材质部分与 LiquidGlass.fx 逐项一致（视频 / @myna/liquidglass 0.3.0）：
//   02 模糊与提亮: blur(2px) saturate(1.8|1.6) brightness(1.06|0.8)
//   03 边缘折射  : offset = -n * refraction * rim * (1 - d/rim)^falloff - magnify * delta
//                  红 1+dispersion / 绿 1 / 蓝 1-dispersion（±15%），边宽 44px、1.1 倍边宽
//   04 着色      : 半透明颜色（浅色白 6%–22% / 深色 rgb(20 20 24) 16%–38%，按 busyness 自动）
//   05 边缘光    : 左上亮线 + 右下柔线 + 左上内发光
// 原有 Siri 功能保留：中心横向色散光带（Band）、展开度（Reveal）、录屏兼容内部透明模式。
//
// 编译: fxc /T ps_3_0 /E main /Fo LensGlow.gshader LensGlow.fx

float2 Resolution     : register(c0);  // 元素尺寸（物理像素）
float2 Center         : register(c1);  // 玻璃中心（元素内坐标）
float4 Shape          : register(c2);  // x=rim(px)
float4 Lens           : register(c3);  // x=refraction y=falloff z=magnify w=dispersion
float4 Filter         : register(c4);  // x=blur(px) y=saturate z=brightness w=tintAlpha
float4 TintColor      : register(c5);  // rgb=着色颜色
float2 BackdropSize   : register(c6);  // 抓屏图像尺寸
float2 BackdropOffset : register(c7);  // 元素原点在抓屏图中的偏移
float4 Rim            : register(c8);  // x=rimA y=rimB z=innerGlow w=surfaceOpacity
float4 Band           : register(c9);  // x=光带半宽 y=光带核心亮度 z=光带强度 w=光带收拢度
float4 Extra          : register(c10); // x=DPI 缩放 y=展开度 z=内部仅染色权重(兼容模式)

sampler InputSampler : register(s0);

/// 椭圆有符号距离场（隐函数一阶近似，<=0 在内部）
float sdEllipse(float2 p, float2 ab)
{
    float2 safe = max(ab, float2(0.001, 0.001));
    float2 n = p / safe;
    float f = dot(n, n) - 1.0;
    float2 grad = 2.0 * p / (safe * safe);
    float g = length(grad);
    return g > 1e-6 ? f / g : -min(safe.x, safe.y);
}

/// 椭圆的解析梯度方向（指向外侧）
float2 ellipseNormal(float2 p, float2 ab)
{
    float2 safe = max(ab, float2(0.001, 0.001));
    float2 grad = 2.0 * p / (safe * safe);
    float g = length(grad);
    return g > 1e-6 ? grad / g : float2(0.0, -1.0);
}

float3 SampleBackdrop(float2 coord)
{
    float2 uv = (coord + BackdropOffset) / max(BackdropSize, float2(1.0, 1.0));
    return tex2D(InputSampler, saturate(uv)).rgb;
}

/// 单通道：按通道色散倍率位移后取 5 抽头十字高斯模糊（近似 CSS blur）。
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

float3 ApplyFilter(float3 c, float sat, float bri)
{
    float l = dot(c, float3(0.213, 0.715, 0.072));
    return lerp(float3(l, l, l), c, sat) * bri;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 coord = uv * Resolution;
    float2 local = coord - Center;
    float2 halfSize = Resolution * 0.5;
    float half = min(halfSize.x, halfSize.y);

    float d = sdEllipse(local, halfSize);
    if (d > 0.0)
    {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float inward = max(0.0, -d);
    float rim = min(max(Shape.x, 0.0), half);

    // 03 边缘折射：法线指向外侧
    float2 n = ellipseNormal(local, halfSize);
    float m = inward < rim
        ? Lens.x * rim * pow(saturate(1.0 - inward / max(rim, 0.001)), Lens.y)
        : 0.0;
    float2 offset = float2(-n.x * m - Lens.z * local.x, -n.y * m - Lens.z * local.y);

    // 02 模糊与提亮 + 03 色散
    float sigma = max(Filter.x, 0.0);
    float disp = Lens.w;
    float3 glass;
    if (disp < 0.001)
    {
        glass = SampleChannel(coord, offset, 1.0, sigma, 1);
        glass = float3(
            SampleChannel(coord, offset, 1.0, sigma, 0),
            glass.g,
            SampleChannel(coord, offset, 1.0, sigma, 2));
    }
    else
    {
        glass.r = SampleChannel(coord, offset, 1.0 + disp, sigma, 0);
        glass.g = SampleChannel(coord, offset, 1.0, sigma, 1);
        glass.b = SampleChannel(coord, offset, 1.0 - disp, sigma, 2);
    }
    glass = ApplyFilter(glass, Filter.y, Filter.z);

    // 04 着色
    float tintAlpha = saturate(Filter.w);
    glass = lerp(glass, TintColor.rgb, tintAlpha);

    // 05 边缘光（内发光）：radial-gradient(at 0 0, rgba(255,255,255,0.3*rimA), transparent 55%)
    float farDist = length(Resolution);
    float glow = Rim.z * saturate(1.0 - length(coord) / max(farDist * 0.55, 1e-3));
    glass = lerp(glass, float3(1.0, 1.0, 1.0), saturate(glow));

    // 05 边缘光（亮线）：左上 rimA、右下 rimB
    float s = max(Extra.x, 0.001);
    float edgeLine = 1.0 - smoothstep(0.4 * s, 1.6 * s, inward);
    float wA = saturate(dot(n, normalize(float2(-1.0, -1.0))));
    float wB = saturate(dot(n, normalize(float2(1.0, 1.0))));
    float rimAlpha = saturate(edgeLine * (wA * Rim.x + wB * Rim.y));
    glass = lerp(glass, float3(1.0, 1.0, 1.0), rimAlpha);

    // ---- Siri 中心横向色散光带（保留原有状态动画） ----
    float2 shift = offset; // 横向位移沿用视频折射位移
    float2 bandLocal = float2(local.x - shift.x * 0.60, local.y);

    float halfW = max(Resolution.x * 0.5, 0.001);
    float halfH = max(Resolution.y * 0.5, 0.001);
    float nx = saturate(abs(bandLocal.x) / halfW);
    float ny = local.y / halfH;

    float collapse = saturate(Band.w);
    float bandHalfWidth = max(0.05, Band.x * (1.0 - collapse * 0.92));
    float across = saturate(1.0 - nx / bandHalfWidth);
    float core = pow(across, 1.35);
    float halo = pow(across, 0.45);

    float vert = exp(-ny * ny * 52.0);
    float vertOffset = (local.y - Resolution.y * 0.04) / halfH;
    float vertShifted = exp(-vertOffset * vertOffset * 52.0);

    float intensity = Band.z;
    float bright = core * vertShifted * intensity;

    float3 warm = float3(1.00, 0.58, 0.24);
    float3 cool = float3(0.30, 0.68, 1.00);
    float3 white = float3(1.00, 0.98, 0.94);

    float side = saturate(bandLocal.x / halfW * 0.5 + 0.5);
    float3 edgeTint = lerp(cool, warm, side);
    float3 bandColor = lerp(edgeTint, white, core);
    bandColor = lerp(bandColor, white, saturate(Band.y));

    float haloAmount = halo * vert * intensity * 0.42;
    float3 haloColor = lerp(edgeTint, white, 0.25);

    float3 emissive = bandColor * bright * Band.y * 1.55 + haloColor * haloAmount;

    glass += emissive;

    float coverage = 1.0 - smoothstep(-1.0, 0.0, d);
    float opacity = saturate(Rim.w);
    if (opacity <= 0.001)
    {
        opacity = 1.0;
    }

    // 录屏兼容模式（Extra.z = 1）：内部只输出染色 + 自发光，真实桌面由窗口透出。
    float compat = saturate(Extra.z);
    float emiAlpha = saturate(dot(emissive, float3(0.33, 0.33, 0.34)));

    float darkAlpha = saturate(tintAlpha + emiAlpha);
    float interiorAlpha = lerp(1.0, darkAlpha, compat);
    float3 interiorColor = lerp(glass, TintColor.rgb + emissive, compat);

    float surfaceAlpha = coverage * opacity * interiorAlpha;

    // 展开度：透镜从胶囊里"长出来"时，内部先透明再变实
    float reveal = saturate(Extra.y);
    surfaceAlpha *= smoothstep(0.0, 0.35, reveal);

    return float4(interiorColor * surfaceAlpha, surfaceAlpha);
}
