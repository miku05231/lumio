// Every pass is one triangle that covers the current viewport. Texels are read by integer position,
// so nothing depends on sampler state except the chroma upsampling of the viewer.
cbuffer Constants : register(b0)
{
    float4 A;
    float4 B;
    float4 C;
    float4 D;
    float4 E;
};

Texture2D<float4> Src0 : register(t0);
Texture2D<float4> Src1 : register(t1);
Texture2D<float4> Src2 : register(t2);
SamplerState Linear : register(s0);

float4 VsMain(uint id : SV_VertexID) : SV_Position
{
    return float4(id == 1 ? 3 : -1, id == 2 ? -3 : 1, 0, 1);
}

// A.xy viewport origin, A.zw source origin: plain copy.
float4 PsCopy(float4 pos : SV_Position) : SV_Target
{
    return float4(Src0.Load(int3(int2(pos.xy - A.xy) + int2(A.zw), 0)).rgb, 1);
}

// ---- capture side -------------------------------------------------------------------------

// Turns a rotated or HDR desktop into an upright SDR picture.
// A.xy source size, A.z quarter turns of the display, A.w scRGB value of SDR white (0 = already SDR).
float4 PsIngest(float4 pos : SV_Position) : SV_Target
{
    int2 p = int2(pos.xy), s = int2(A.xy), q = p;
    int turn = (int)A.z;
    if (turn == 1) q = int2(p.y, s.y - 1 - p.x);
    else if (turn == 2) q = s - 1 - p;
    else if (turn == 3) q = int2(s.x - 1 - p.y, p.x);
    float3 c = Src0.Load(int3(q, 0)).rgb;
    if (A.w > 0)
    {
        c = max(c / A.w, 0);
        float peak = max(c.r, max(c.g, c.b));
        // Highlights above SDR white roll off instead of clipping, the hue stays.
        if (peak > 0.8) c *= (0.8 + 0.2 * (1 - exp(-(peak - 0.8) / 0.2))) / peak;
        c = c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1 / 2.4) - 0.055;
    }
    return float4(saturate(c), 1);
}

// Pointer over a saved copy of the desktop below it.
// A.xy viewport origin, B.xy first pointer texel, C.x: 0 alpha blend, 1 mask (alpha 0 replaces, 1 inverts with XOR).
float4 PsPointer(float4 pos : SV_Position) : SV_Target
{
    int2 p = int2(pos.xy - A.xy);
    float3 below = Src0.Load(int3(p, 0)).rgb;
    float4 c = Src1.Load(int3(p + int2(B.xy), 0));
    if (C.x < 0.5) return float4(lerp(below, c.rgb, c.a), 1);
    if (c.a < 0.5) return float4(c.rgb, 1);
    uint3 x = (uint3)round(below * 255) ^ (uint3)round(c.rgb * 255);
    return float4(x / 255.0, 1);
}

// BGRA to NV12, BT.709 limited range. Chroma sits on the left luma column, between two rows (type 0).
float PsLuma(float4 pos : SV_Position) : SV_Target
{
    float3 c = Src0.Load(int3(pos.xy, 0)).rgb;
    return 16.0 / 255 + dot(c, float3(0.2126, 0.7152, 0.0722)) * (219.0 / 255);
}

float2 PsChroma(float4 pos : SV_Position) : SV_Target
{
    int2 p = int2(pos.xy) * 2, m = int2(A.xy) - 1;
    int l = max(p.x - 1, 0), r = min(p.x + 1, m.x), y1 = min(p.y + 1, m.y);
    float3 c = Src0.Load(int3(l, p.y, 0)).rgb + 2 * Src0.Load(int3(p, 0)).rgb + Src0.Load(int3(r, p.y, 0)).rgb
             + Src0.Load(int3(l, y1, 0)).rgb + 2 * Src0.Load(int3(p.x, y1, 0)).rgb + Src0.Load(int3(r, y1, 0)).rgb;
    c /= 8;
    float y = dot(c, float3(0.2126, 0.7152, 0.0722));
    return 128.0 / 255 + float2((c.b - y) / 1.8556, (c.r - y) / 1.5748) * (224.0 / 255);
}

// ---- viewer side --------------------------------------------------------------------------

// A.xy visible size in luma texels, A.z 1 = three planes (I420), A.w sample scale (10 bit in 16 bit texels).
// B: x luma offset, y luma scale, z chroma scale, w unused. C: Cr to R, Cb to G, Cr to G, Cb to B. D.xy chroma texture size.
float4 PsYuv(float4 pos : SV_Position) : SV_Target
{
    float y = Src0.Load(int3(pos.xy, 0)).r * A.w;
    // Position of this luma texel in chroma texels: cosited horizontally, half way vertically.
    float2 at = float2(floor(pos.x) * 0.5 + 0.5, pos.y * 0.5);
    float2 last = ceil(A.xy * 0.5) - 0.5;
    float2 uv = clamp(at, 0.5, last) / D.xy;
    float2 c;
    if (A.z > 0.5) c = float2(Src1.SampleLevel(Linear, uv, 0).r, Src2.SampleLevel(Linear, uv, 0).r);
    else c = Src1.SampleLevel(Linear, uv, 0).rg;
    y = (y - B.x) * B.y;
    c = (c * A.w - 128.0 / 255) * B.z;
    return float4(saturate(float3(y + C.x * c.y, y + C.y * c.x + C.z * c.y, y + C.w * c.x)), 1);
}

// ---- resampling in two passes -------------------------------------------------------------

// A.xy viewport origin, A.z source start, A.w source texels per target texel, B.x axis (0 = x, 1 = y),
// B.y last source texel on the axis, B.zw offset on the other axis (source, minus viewport handled by A).
// Catmull-Rom that widens with the reduction: crisp when enlarging, no shimmer when reducing.
float Cubic(float x)
{
    x = abs(x);
    return x < 1 ? (1.5 * x - 2.5) * x * x + 1 : x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0;
}

float4 PsResample(float4 pos : SV_Position) : SV_Target
{
    float2 d = pos.xy - A.xy;
    bool down = B.x > 0.5;
    float centre = A.z + (down ? d.y : d.x) * A.w - 0.5;
    int cross = (int)floor(down ? d.x : d.y) + (int)B.z;
    float wide = max(A.w, 1);
    int first = (int)floor(centre - 2 * wide) + 1, last = (int)floor(centre + 2 * wide), end = (int)B.y;
    float3 sum = 0;
    float weight = 0;
    [loop] for (int i = first; i <= last; i++)
    {
        float w = Cubic((i - centre) / wide);
        int t = clamp(i, 0, end);
        sum += w * Src0.Load(down ? int3(cross, t, 0) : int3(t, cross, 0)).rgb;
        weight += w;
    }
    return float4(saturate(sum / weight), 1);
}
