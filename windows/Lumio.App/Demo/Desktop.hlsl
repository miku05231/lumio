// Synthetic remote screens for --demo: a procedural landscape, a moving "video" area and a layer with windows and text.
cbuffer Frame : register(b0)
{
    float4 dst;      // picture rectangle in target pixels: x, y, w, h
    float2 video;    // picture size
    float time;
    float variant;   // 0 workstation, 1 laptop, 2 phone, 3 tablet, 4 this computer
    float4 live;     // moving area in picture pixels
    float4 tap;      // last click: x, y in 0..1, age in seconds, unused
};
Texture2D layer : register(t0);
SamplerState smp : register(s0);

float hash(float n) { return frac(sin(n) * 43758.5453); }
float noise(float x) { float i = floor(x), f = frac(x); f = f * f * (3 - 2 * f); return lerp(hash(i), hash(i + 1), f); }
float ridge(float x, float seed) { return noise(x * 2.1 + seed) * 0.55 + noise(x * 5.3 + seed * 3) * 0.28 + noise(x * 13.0 + seed * 7) * 0.09; }

struct Look { float3 top, low, sun, nearC, farC; float2 at; float r; };
Look pick(int v)
{
    Look l;
    l.top = float3(0.62, 0.80, 0.78); l.low = float3(0.97, 0.90, 0.80); l.sun = float3(1.0, 0.97, 0.88);
    l.nearC = float3(0.06, 0.25, 0.24); l.farC = float3(0.62, 0.76, 0.73); l.at = float2(0.70, 0.34); l.r = 0.055;
    if (v == 1) { l.top = float3(0.03, 0.08, 0.09); l.low = float3(0.15, 0.30, 0.30); l.sun = float3(0.93, 0.95, 0.90); l.nearC = float3(0.01, 0.04, 0.045); l.farC = float3(0.13, 0.26, 0.26); l.at = float2(0.22, 0.24); l.r = 0.035; }
    if (v == 2) { l.top = float3(0.10, 0.31, 0.31); l.low = float3(0.98, 0.80, 0.62); l.sun = float3(1.0, 0.93, 0.78); l.nearC = float3(0.03, 0.13, 0.14); l.farC = float3(0.58, 0.55, 0.47); l.at = float2(0.62, 0.55); l.r = 0.07; }
    if (v == 3) { l.top = float3(0.90, 0.91, 0.86); l.low = float3(0.98, 0.95, 0.88); l.sun = float3(0.95, 0.72, 0.45); l.nearC = float3(0.35, 0.47, 0.40); l.farC = float3(0.82, 0.85, 0.78); l.at = float2(0.30, 0.36); l.r = 0.07; }
    if (v == 4) { l.top = float3(0.16, 0.46, 0.45); l.low = float3(0.80, 0.90, 0.84); l.sun = float3(1.0, 0.98, 0.90); l.nearC = float3(0.03, 0.17, 0.17); l.farC = float3(0.44, 0.66, 0.62); l.at = float2(0.66, 0.42); l.r = 0.05; }
    return l;
}

float3 landscape(float2 uv, float aspect, float t, int v)
{
    Look l = pick(v);
    float3 c = lerp(l.top, l.low, smoothstep(0.0, 0.62, uv.y));
    float2 d = (uv - l.at) * float2(aspect, 1);
    float r = length(d);
    c = lerp(c, l.sun, smoothstep(l.r + 0.002, l.r - 0.002, r));
    c += l.sun * 0.16 * exp(-r * 5.0) * (v == 1 ? 0.5 : 1.0);
    [unroll] for (int i = 0; i < 5; i++)
    {
        float k = i / 4.0;
        float x = uv.x * aspect * lerp(0.9, 0.55, k) + t * lerp(0.002, 0.012, k);
        float h = lerp(0.50, 0.92, k) - ridge(x, 3.7 + i * 11.3) * lerp(0.20, 0.26, k);
        float3 hill = lerp(l.farC, l.nearC, pow(k, 0.8));
        hill = lerp(hill, l.low, 0.35 * saturate((uv.y - h) * 2.6) * (1 - k));
        c = lerp(c, hill, smoothstep(-0.0012, 0.0012, uv.y - h));
    }
    return c;
}

float3 film(float2 uv, float aspect, float t)
{
    // Evening sea: the area that visibly moves at full frame rate.
    float horizon = 0.56;
    float3 c = lerp(float3(0.07, 0.22, 0.24), float3(0.98, 0.72, 0.48), pow(saturate(uv.y / horizon), 1.6));
    float2 s = float2(0.5 + 0.22 * sin(t * 0.22), 0.46);
    float r = length((uv - s) * float2(aspect, 1));
    c = lerp(c, float3(1.0, 0.93, 0.80), smoothstep(0.072, 0.066, r));
    if (uv.y > horizon)
    {
        float z = 1.0 / (uv.y - horizon + 0.035);
        float w = sin(z * 3.1 - t * 2.6 + sin(uv.x * 9 + t) * 0.7) * sin(uv.x * 34 * aspect / (z * 0.35) + t * 1.2);
        c = lerp(float3(0.05, 0.19, 0.21), float3(0.72, 0.52, 0.38), exp(-abs(uv.x - s.x) * 5.0) * (0.55 + 0.45 * w));
        c += 0.05 * w;
    }
    float boat = frac(t * 0.03) * 1.2 - 0.1;
    float2 b = (uv - float2(boat, horizon + 0.012 + 0.003 * sin(t * 2))) * float2(aspect, 1);
    float hull = step(abs(b.x), 0.045 - b.y * 0.8) * step(0, b.y) * step(b.y, 0.016);
    float sail = step(-0.09, b.y) * step(b.y, -0.006) * step(0, b.x) * step(b.x, (b.y + 0.09) * 0.5);
    c = lerp(c, float3(0.04, 0.10, 0.11), saturate(hull + sail));
    // Player progress line
    if (uv.y > 0.965) c = uv.x < frac(t / 90.0 + 0.31) ? float3(0.22, 0.77, 0.73) : c * 0.6 + 0.12;
    return c;
}

struct V { float4 pos : SV_Position; };
V vs(uint id : SV_VertexID) { V o; o.pos = float4((id == 1) ? 3 : -1, (id == 2) ? -3 : 1, 0, 1); return o; }

float4 ps(V i) : SV_Target
{
    float2 uv = (i.pos.xy - dst.xy) / dst.zw;
    if (any(uv < 0) || any(uv > 1)) return float4(0, 0, 0, 1);
    float aspect = video.x / video.y;
    float2 px = uv * video;
    float3 c = landscape(uv, aspect, time, (int)variant);
    float4 top = layer.SampleLevel(smp, uv, 0);
    // Minified pictures (device cards) read the layer several times instead of using mip maps.
    float2 step2 = 1.0 / dst.zw;
    if (video.x > dst.z * 1.3)
    {
        top = 0;
        [unroll] for (int a = 0; a < 4; a++) [unroll] for (int b = 0; b < 4; b++)
            top += layer.SampleLevel(smp, uv + (float2(a, b) - 1.5) * 0.25 * step2, 0);
        top /= 16;
    }
    c = c * (1 - top.a) + top.rgb;
    if (live.z > 0)
    {
        float2 q = (px - live.xy) / live.zw;
        if (all(q >= 0) && all(q <= 1)) c = film(q, live.z / live.w, time);
    }
    if (tap.z < 0.5)
    {
        float r = length((uv - tap.xy) * float2(aspect, 1));
        float ring = 0.008 + tap.z * 0.07;
        c = lerp(c, float3(0.22, 0.77, 0.73), smoothstep(0.004, 0.0, abs(r - ring)) * (1 - tap.z * 2));
    }
    return float4(c, 1);
}
