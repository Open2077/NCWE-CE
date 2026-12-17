// SPDX-License-Identifier: GPL-3.0-only
namespace NCWE.Core.MeshEditing;

// For sets of packed keys (an edge as (low << 32) | high, a part's edge as part << 52 | ...): a long's
// own hash is its two halves XORed, so the edges of a mesh (two nearby vertex numbers) fall into a
// few thousand buckets and a set of 100,000 of them turned quadratic (135 ms for one UV map). The
// key is multiplied by the golden ratio's bits first (Fibonacci hashing).
public sealed class MixedKeys : IEqualityComparer<long>
{
    public static readonly MixedKeys Instance = new();
    public bool Equals(long a, long b) => a == b;
    public int GetHashCode(long key) => (int)((ulong)key * 0x9E3779B97F4A7C15UL >> 32);
}
