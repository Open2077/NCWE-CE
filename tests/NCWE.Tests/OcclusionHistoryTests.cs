// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;

// The temporal filter of the ambient occlusion (OcclusionHistory): still in a still view, quick while the camera moves.
static class OcclusionHistoryTests
{
    public static void Run(Action<bool, string> check)
    {
        check(OcclusionHistory.Weight(0) == OcclusionHistory.Moving, "Occlusion history: a moving camera keeps the short history");
        bool grows = true;
        for (int i = 0; i < 200; i++) grows &= OcclusionHistory.Weight(i + 1) >= OcclusionHistory.Weight(i);
        check(grows && OcclusionHistory.Weight(200) == OcclusionHistory.Still, "Occlusion history: a still view settles, up to the longest history");
        // The same noise through the filter, moving and still; and a shade that is gone, 1.5 s later at 30 frames a second.
        double Left(Func<int, float> weight)
        {
            var random = new Random(3); double h = .5, sum = 0; int n = 0;
            for (int i = 0; i < 20000; i++) { float w = weight(i); h = h * w + random.NextDouble() * (1 - w); if (i > 200) { sum += (h - .5) * (h - .5); n++; } }
            return Math.Sqrt(sum / n);
        }
        double moving = Left(_ => OcclusionHistory.Moving), still = Left(OcclusionHistory.Weight);
        check(still < moving * .75, $"Occlusion history: a still view boils less ({still:0.000} against {moving:0.000})");
        double ghost = 1; for (int i = 0; i < 45; i++) ghost *= OcclusionHistory.Weight(1000);
        check(ghost < .01, $"Occlusion history: the shade of an edited object is gone before the view stops drawing ({ghost:0.0000})");
    }
}
