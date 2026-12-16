using System.Runtime.CompilerServices;

namespace LivingEcosystem.Core;

/// <summary>
/// Deterministic PRNG and hashing utilities.
/// Never uses System.Random or wall-clock time so MeitouClient's mod-check stays 100% deterministic.
/// </summary>
public static class DeterministicRng
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong SplitMix64(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong HashString(string value)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in value)
        {
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return hash;
    }

    public static ulong NextUInt64(ulong worldSeed, ulong tick, string purpose, ulong counter = 0)
    {
        ulong mixed = worldSeed ^ (tick * 0x9E3779B97F4A7C15UL) ^ HashString(purpose) ^ (counter * 0xBF58476D1CE4E5B9UL);
        return SplitMix64(mixed);
    }

    public static double NextDouble(ulong worldSeed, ulong tick, string purpose, ulong counter = 0)
    {
        ulong value = NextUInt64(worldSeed, tick, purpose, counter);
        return (value >> 11) * (1.0 / (1UL << 53));
    }

    public static int NextInt(ulong worldSeed, ulong tick, string purpose, int minInclusive, int maxExclusive, ulong counter = 0)
    {
        if (maxExclusive <= minInclusive) return minInclusive;
        ulong range = (ulong)(maxExclusive - minInclusive);
        return minInclusive + (int)(NextUInt64(worldSeed, tick, purpose, counter) % range);
    }
}

/// <summary>
/// Zero-allocation generic struct hasher interface (fixes FPS-6: avoids boxing & heap allocation on Hash).
/// </summary>
public interface IEcosystemHasher
{
    void Add(int value);
    void Add(long value);
    void Add(ulong value);
    void Add(double value);
    void Add(bool value);
    void Add(string value);
}

/// <summary>
/// Value-type FNV-1a 64-bit state hasher (0 heap bytes when passed via ref generic <THasher>).
/// </summary>
public struct FnvStateHasher : IEcosystemHasher
{
    public ulong Value { get; private set; }

    public FnvStateHasher()
    {
        Value = 14695981039346656037UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Mix(ulong v)
    {
        Value ^= v;
        Value *= 1099511628211UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int value) => Mix((ulong)(uint)value);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(long value) => Mix((ulong)value);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(ulong value) => Mix(value);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(double value) => Mix((ulong)BitConverter.DoubleToInt64Bits(value == 0.0 ? 0.0 : value));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(bool value) => Mix(value ? 1UL : 0UL);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(string value) => Mix(DeterministicRng.HashString(value ?? string.Empty));
}
