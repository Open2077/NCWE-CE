// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Core;

// Performance work that can be turned off for a comparison on the same build:
// NCWE_PERF_OFF=name[,name...] (or "all"). Read once at start. scripts/profile-navigation.ps1
// takes -Environment NCWE_PERF_OFF=... to measure what each one brings.
public static class PerfSwitches
{
    private static readonly HashSet<string> Off = new((Environment.GetEnvironmentVariable("NCWE_PERF_OFF") ?? "")
        .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
    private static readonly bool None = Off.Contains("all");

    public static bool On(string name) => !None && !Off.Contains(name);

    // Work that is off unless asked for, while it is being tried: NCWE_PERF_TRY=name[,name...].
    private static readonly HashSet<string> Tried = new((Environment.GetEnvironmentVariable("NCWE_PERF_TRY") ?? "")
        .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
    public static bool Try(string name) => Tried.Contains(name);
    public static string Disabled => string.Join(",", Off.Order(StringComparer.OrdinalIgnoreCase));
}
