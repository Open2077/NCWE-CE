// SPDX-License-Identifier: GPL-3.0-only
// The last step of a pixel, shared by every stage that draws light into the frame: Studio's ACES curve, or the game's
// colour LUT (GradeLut.cs) in the game render, with the exposure of the frame (TimeExposure.y).
// The including shader declares StudioParams (t126) and TimeExposure.
namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	private const string GradeFunction = """
    float3 Aces(float3 x) { return saturate((x*(2.51*x+.03))/(x*(2.43*x+.59)+.14)); }
    Texture3D<float4> GradeLut : register(t125);
    SamplerState GradeSampler : register(s6);
    float3 GameGrade(float3 x) {
      float3 s = saturate(x);
      float3 l = StudioParams[5].x > 1.5 ? (x > .010591 ? .247190*log10(5.555556*x + .052272) + .385537 : 5.367655*x + .092809)
        : StudioParams[5].x > .5 ? (s <= .0031308 ? 12.92*s : 1.055*pow(s, 1/2.4) - .055) : s;
      float3 o = saturate(GradeLut.SampleLevel(GradeSampler, l*(31./32) + .5/32, 0).rgb);
      return StudioParams[5].y > .5 ? o : (o <= .0031308 ? 12.92*o : 1.055*pow(o, 1/2.4) - .055);
    }
    float3 Display(float3 c) { return StudioParams[4].x > .5 ? GameGrade(max(c*TimeExposure.y, 0)) : pow(Aces(c*TimeExposure.y), 1/2.2); }
    // The light behind a shown colour, searched for by Newton's steps in stops, by the curve's own slope: a fixed step swings around
    // where the curve is steep (rings on dark walls). White comes from any light past the curve's end: the least is taken.
    float3 Undisplay(float3 shown) {
      float most = 16/max(TimeExposure.y, 1e-6); float3 light = clamp(pow(max(shown, 0), 2.2)*.3/max(TimeExposure.y, 1e-6), most*1e-6, most), aim = log2(clamp(shown, 0, .98) + .002);
      [unroll] for (uint k = 0; k < 5; k++) {
        float3 at = log2(Display(light) + .002), slope = clamp((log2(Display(light*1.19) + .002) - at)*4, .15, 6);
        light = clamp(light*exp2(clamp((aim - at)/slope, -3, 3)), most*1e-6, most);
      }
      return light;
    }
    // The frame holds 8 bits of a shown colour, and white hides how bright a lamp is: an opaque pixel keeps in its alpha how far its
    // exposed light goes past 1, in stops over 12 (1: not at all). StudioParams[32].x: 1 while the frame keeps it, off in a preview.
    float Beyond(float3 c) { return StudioParams[32].x > .5 && StudioParams[14].w < .5 ? 1 - saturate(log2(max(max(c.r, max(c.g, c.b))*TimeExposure.y, 1))/12) : 1; }
    // White also hides the light's hue (a bluish tube's glow is blue): a pixel that goes white keeps it as a tint of a few levels, too
    // faint to see. In: the light, and the colour the curve gives it.
    static const float HueKept = .04;
    float3 HueIn(float3 c, float3 shown) {
      if (StudioParams[32].x < .5 || StudioParams[14].w > .5) return shown;
      float3 hue = max(c, 0)/max(max(c.r, max(c.g, c.b)), 1e-6);
      return lerp(shown, 1 - HueKept*(1 - hue), saturate((min(shown.r, min(shown.g, shown.b)) - .9)/.06));
    }
    // The light behind a pixel of the frame, what it keeps past white included. A pane or smoke drawn over a lamp darkens it: no more
    // than its shown colour then.
    float3 LightBehind(float4 shown) {
      float3 light = Undisplay(shown.rgb); float past = (1 - shown.a)*12; if (StudioParams[32].x < .5 || past < .02) return light;
      float most = max(light.r, max(light.g, light.b)), top = max(shown.r, max(shown.g, shown.b)), least = min(shown.r, min(shown.g, shown.b));
      float full = max(exp2(past)/max(TimeExposure.y, 1e-6), most); float3 hue = saturate(1 - (1 - shown.rgb)/HueKept);
      return lerp(light, lerp(light*(full/max(most, 1e-6)), full*hue, saturate((least - .93)/.03)), saturate(top*4 - 2.6));
    }
    // The game's vignette (VignetteAreaSettings: radius .24, exponent 8), before the curve. ndc: -1 to 1; StudioParams[5].z the frame's
    // width over its height, .w the radius, 0 when it is off.
    float Vignette(float2 ndc) { float a = StudioParams[5].z; return StudioParams[5].w > 0 ? pow(1 + StudioParams[5].w*dot(ndc*float2(a, 1), ndc*float2(a, 1))/(a*a + 1), -8) : 1; }

    """;
}
