// SPDX-License-Identifier: GPL-3.0-only
// The light of one lamp on a point, as the game's lighting pass adds it up (m_shaderLightsComputeGlobalLocalShadows, 2.5).
// - Distance: to the lamp's centre; for a capsule d^2 = (a.b + |a||b|) / 2, a and b the ways to its two ends.
// - Falloff: (1 - (d^2 / r^2)^2)^2 / d^2, or 1 - d / r for a linear lamp; at most LampClamp for a lamp with clampAttenuation; what is
//   left under twice .01 / (the sum of the lamp's colour) runs out to 0 (LightShape.c.y holds that share).
// - Cone: saturate(scale cos - offset) to the power of the lamp's softness; a capsule's is taken from the nearest point of its axis.
// - Diffuse: albedo / pi times Disney's term, normalised (1 - .33775 roughness); a capsule's cosine is the mean of its ends', and
//   a source of radius r keeps some light just under the horizon.
// - Highlight: GGX with the roughness biased by the lamp's own, from the point of the source nearest to the reflection.
// A lamp without a node of the game's or the project's (LightShape.b.z = 0) keeps Studio's point falloff.
namespace NCWE.Render;

public sealed partial class D3DRenderer
{
	// The master environment's worldLightingConfig.lightAttenuationClamp.
	internal const float LampClamp = 18f;

	private const string LampFunctions = """
    struct LampAt { float3 to, a, b; float la, lb, d2, light; };
    LampAt LampTo(uint li, PreviewLight l, float3 p) {
      LampAt o; LightShape s = LightShapes[li]; float3 h = s.b.z < .5 ? 0 : s.a.xyz; bool capsule = dot(h, h) > 1e-8;
      o.to = l.position - p; o.a = o.to - h; o.b = o.to + h; o.la = o.lb = 1; o.d2 = o.light = 0;
      // Out of reach (d2 is never under |to|^2 - |h|^2): most of a cell's lamps, for next to nothing.
      [branch] if (dot(o.to, o.to) - dot(h, h) >= l.radius*l.radius) return o;
      o.la = max(length(o.a), 1e-4); o.lb = max(length(o.b), 1e-4);
      o.d2 = capsule ? (dot(o.a, o.b) + o.la*o.lb)*.5 : dot(o.to, o.to);
      float x = o.d2/(l.radius*l.radius), w = saturate(1 - x*x), att = w*w/(s.b.z < .5 ? o.d2 + 1 : max(o.d2, 1e-4));
      if (s.b.x > .5) att = 1 - saturate(sqrt(x));
      if (s.d.w > 0) att = min(att, s.d.w);
      if (att < 2*s.c.y) att = saturate(att - s.c.y)*2;
      o.light = att*LightFlicker(s);
      [branch] if (l.spot > .5 && att > 0) {
        float3 c = o.to;
        if (capsule) c = o.a + 2*h*saturate(-dot(o.a, h)/(2*dot(h, h)));
        float cone = saturate((dot(-c, l.direction)/max(length(c), 1e-4) - l.cosOuter)/max(l.cosInner - l.cosOuter, 1e-3));
        o.light *= s.d.y > 0 ? pow(max(cone, 1e-5), s.d.y)*(cone > 0) : cone;
      }
      return o;
    }
    float LampCos(uint li, LampAt o, float3 n) {
      LightShape s = LightShapes[li];
      if (s.b.z < 1.5) return saturate(dot(n, o.to)/max(length(o.to), 1e-4));
      float x = (dot(n, o.a)/o.la + dot(n, o.b)/o.lb)*.5, e = sqrt(saturate(s.d.x*s.d.x/max(o.d2, 1e-6)));
      if (x < e) { float m = max(x, -e) + e; x = m*m/(4*e); }
      return saturate(x);
    }
    // What the diffuse term is multiplied by. V: towards the eye.
    float LampDiffuse(uint li, LampAt o, float3 V, float NoL, float NoV, float rough) {
      float3 a = o.a/o.la, b = o.b/o.lb;
      float LoH = saturate((dot(a, normalize(a + V)) + dot(b, normalize(b + V)))*.5);
      float k = (2*LoH*LoH + .5)*rough - 1, u = 1 - NoL, v = 1 - NoV, u2 = u*u, v2 = v*v;
      return (1 + u2*u2*u*k)*(1 + v2*v2*v*k)*(1 - .33775*rough);
    }
    // The highlight, its cosine included. rough: the surface's own.
    float3 LampSpecular(uint li, LampAt o, float3 n, float3 V, float NoL, float NoV, float rough, float3 f0) {
      LightShape s = LightShapes[li];
      float r = clamp(rough + s.d.z, .04, 1), al = r*r, k = 1; float3 c = o.to;
      if (s.b.z > 1.5 && StudioParams[18].x > .5) {
        float3 R = normalize(lerp(n, 2*dot(n, V)*n - V, (sqrt(1 - al) + al)*(1 - al)));
        float3 h = o.b - o.a; float len2 = dot(h, h), size = max(s.d.x, .01);
        if (len2 > 1e-8) {
          float rl = dot(R, h);
          c = o.a + h*saturate(dot(o.a, rl*R - h)/max(len2 - rl*rl, 1e-6));
          k = al/(al + sqrt(len2)/max(length(o.to), 1e-4))*1.5707963*saturate(dot(n, normalize(c)));
        }
        float3 off = dot(c, R)*R - c; c += off*saturate(size/max(length(off), 1e-5));
        float m = al/saturate(saturate(size/max(length(c), 1e-4))*.5 + al);
        k *= m*m*saturate(s.d.x*100);
      }
      float3 L = c/max(length(c), 1e-4), H = normalize(L + V);
      float a2 = al*al, NoH = saturate(dot(n, H)), q = NoH*NoH*(a2 - 1) + 1;
      float vis = .5/max(sqrt((NoL - NoL*a2)*NoL + a2)*NoV + sqrt((NoV - NoV*a2)*NoV + a2)*NoL, 1e-6), f = 1 - saturate(dot(V, H)), f2 = f*f;
      return (f0 + (1 - f0)*(f2*f2*f))*(min(a2/(q*q*3.14159265)*NoL*vis, 100)*k*s.b.y);
    }

""";
}
