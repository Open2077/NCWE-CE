// SPDX-License-Identifier: GPL-3.0-only
using NCWE.Core;
using WolvenKit.RED4.Types;

namespace NCWE.Formats.Traffic;

public static class CrowdLanes
{
    public static CrowdLaneSettings? Read(worldTrafficLanePersistent lane)
    {
        float length = lane.Length;
        if (length <= 0) return null;
        // Preserve native data whose layout cannot be edited as four daily periods. Geometry
        // edits still keep and stretch it using the existing traffic writer.
        if (lane.CrowdCreationInfo.ConnectedFragments.Any(f => f.DesiredSlotCountsPerTimePeriod.Count != 4 || f.LaneX2 <= f.LaneX1)) return null;
        return new([.. lane.CrowdCreationInfo.ConnectedFragments.Select(f => new CrowdLaneFragment(
            Math.Clamp(f.LaneX1 / length, 0, 1), Math.Clamp(f.LaneX2 / length, 0, 1), f.CrowdCreationDataIndex,
            [.. f.DesiredSlotCountsPerTimePeriod.Select(p => new CrowdLanePeriod(p.SiredSlotsCount, p.NCoeff, p.NCoeffWhenMounted))]))]);
    }

    public static void Write(worldTrafficLanePersistent lane, CrowdLaneSettings settings)
    {
        settings.Validated();
        var existing = lane.CrowdCreationInfo.ConnectedFragments.ToArray();
        lane.CrowdCreationInfo.ConnectedFragments = [];
        for (int i = 0; i < settings.Fragments.Length; i++)
        {
            var source = settings.Fragments[i];
            var fragment = i < existing.Length ? existing[i] : new worldTrafficLaneCrowdFragment();
            fragment.LaneX1 = source.Start * lane.Length; fragment.LaneX2 = source.End * lane.Length; fragment.CrowdCreationDataIndex = source.Profile;
            var periods = new CStatic<worldDesiredSlotsCountInfo>(4);
            foreach (var period in source.Periods) periods.Add(new() { SiredSlotsCount = period.Slots, NCoeff = period.DensityCoefficient, NCoeffWhenMounted = period.MountedDensityCoefficient });
            fragment.DesiredSlotCountsPerTimePeriod = periods;
            lane.CrowdCreationInfo.ConnectedFragments.Add(fragment);
        }
    }
}
