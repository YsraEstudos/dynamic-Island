using System.Collections.Concurrent;

namespace Island.Core.Performance;

/// <summary>
/// Turns the raw "GPU Engine" and "GPU Adapter Memory" counter instances into adapter figures. Pure, so the parsing
/// and the rules can be tested without the counters. Instance names look like
/// <c>pid_1234_luid_0x00000000_0x0000E4D2_phys_0_eng_3_engtype_3D</c>.
/// Instances are parsed once and cached, so a sample does no regular-expression matching and no parsing allocations
/// for instances already seen.
/// </summary>
public static class GpuEngineUsage
{
    private const int MaxCachedInstances = 4096;

    private readonly record struct ParsedInstance(string? Adapter, string? Engine);

    private static readonly ConcurrentDictionary<string, ParsedInstance> Parsed = new(StringComparer.Ordinal);

    /// <summary>
    /// Utilisation of the busiest adapter. For each adapter and engine type the process values are summed and capped
    /// at 100; the adapter takes its busiest engine type, and the result is the busiest adapter. Engines run in
    /// parallel, so the busiest one is the figure that matches what a person sees as "GPU load".
    /// Assumption: this matches Task Manager closely but was not verified against it on real hardware.
    /// </summary>
    public static double? Busiest(IEnumerable<(string Instance, double Value)> samples)
    {
        if (samples is IReadOnlyList<(string Instance, double Value)> list) return Busiest(list);
        return Busiest(samples.ToArray());
    }

    /// <summary>Indexed overload for the PDH sampler's reused list: avoids the enumerator allocation.</summary>
    public static double? Busiest(IReadOnlyList<(string Instance, double Value)> samples)
    {
        var perEngine = new Dictionary<(string Adapter, string Engine), double>();
        for (int i = 0; i < samples.Count; i++)
        {
            (string instance, double value) = samples[i];
            if (!double.IsFinite(value)) continue;

            ParsedInstance parsed = Parse(instance);
            if (parsed.Adapter is not { } adapter || parsed.Engine is not { } engine) continue;

            var key = (adapter, engine);
            perEngine[key] = perEngine.GetValueOrDefault(key) + value;
        }

        if (perEngine.Count == 0) return null;

        var perAdapter = new Dictionary<string, double>();
        foreach (((string adapter, _), double total) in perEngine)
        {
            perAdapter[adapter] = Math.Max(perAdapter.GetValueOrDefault(adapter), Math.Min(total, 100.0));
        }
        return perAdapter.Values.Max();
    }

    /// <summary>Dedicated video memory in use on the adapter with the most of it, in bytes.</summary>
    public static ulong? DedicatedBytes(IEnumerable<(string Instance, double Value)> samples)
    {
        if (samples is IReadOnlyList<(string Instance, double Value)> list) return DedicatedBytes(list);
        return DedicatedBytes(samples.ToArray());
    }

    /// <summary>Indexed overload for the PDH sampler's reused list: avoids the enumerator allocation.</summary>
    public static ulong? DedicatedBytes(IReadOnlyList<(string Instance, double Value)> samples)
    {
        var perAdapter = new Dictionary<string, double>();
        for (int i = 0; i < samples.Count; i++)
        {
            (string instance, double value) = samples[i];
            if (!double.IsFinite(value) || value < 0) continue;

            ParsedInstance parsed = Parse(instance);
            if (parsed.Adapter is not { } adapter) continue;

            perAdapter[adapter] = perAdapter.GetValueOrDefault(adapter) + value;
        }

        if (perAdapter.Count == 0) return null;
        return (ulong)perAdapter.Values.Max();
    }

    private static ParsedInstance Parse(string instance)
    {
        if (Parsed.TryGetValue(instance, out ParsedInstance cached)) return cached;

        ParsedInstance parsed = ParseCore(instance.AsSpan());
        if (Parsed.Count >= MaxCachedInstances) Parsed.Clear();
        Parsed.TryAdd(instance, parsed);
        return parsed;
    }

    private static ParsedInstance ParseCore(ReadOnlySpan<char> instance)
    {
        int search = 0;
        int adapterStart = -1;
        int adapterEnd = -1;
        while (search < instance.Length)
        {
            int relative = instance[search..].IndexOf("phys_".AsSpan(), StringComparison.Ordinal);
            if (relative < 0) return default;

            int start = search + relative + 5;
            int end = start;
            while (end < instance.Length && char.IsAsciiDigit(instance[end])) end++;
            if (end > start)
            {
                adapterStart = start;
                adapterEnd = end;
                break;
            }
            search = start;
        }

        if (adapterStart < 0) return default;
        string adapter = new(instance.Slice(adapterStart, adapterEnd - adapterStart));

        string? engine = null;
        if (adapterEnd + 5 <= instance.Length &&
            instance[adapterEnd..].StartsWith("_eng_".AsSpan(), StringComparison.Ordinal))
        {
            int digitsStart = adapterEnd + 5;
            int digitsEnd = digitsStart;
            while (digitsEnd < instance.Length && char.IsAsciiDigit(instance[digitsEnd])) digitsEnd++;
            if (digitsEnd > digitsStart &&
                digitsEnd + 9 <= instance.Length &&
                instance[digitsEnd..].StartsWith("_engtype_".AsSpan(), StringComparison.Ordinal))
            {
                int typeStart = digitsEnd + 9;
                if (typeStart < instance.Length) engine = new string(instance[typeStart..]);
            }
        }

        return new ParsedInstance(adapter, engine);
    }
}
