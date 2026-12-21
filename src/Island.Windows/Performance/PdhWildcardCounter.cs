using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Island.Windows.Performance;

/// <summary>
/// One PDH query on a wildcard counter path such as <c>\GPU Engine(*)\Utilization Percentage</c>. A single collect
/// reads every instance at once. That is far cheaper than one PerformanceCounter object (and handle) per instance,
/// which the GPU engine category would need hundreds of. English counter names keep it working in any display language.
/// The item layout below is for 64-bit processes; the app ships only win-x64.
/// The native item buffer and the instance-name strings are reused across samples: a sample allocates nothing per
/// instance once the instance names are known.
/// Not thread-safe: the sampler calls it from one thread at a time.
/// </summary>
internal sealed class PdhWildcardCounter : IDisposable
{
    // PDH_CSTATUS_VALID_DATA and PDH_CSTATUS_NEW_DATA: the only item statuses carrying a usable value.
    private const uint CstatusValidData = 0x00000000;
    private const uint CstatusNewData = 0x00000001;
    // PDH_FMT_COUNTERVALUE_ITEM_W on x64: name pointer (8), CStatus (4) + padding (4), double value (8).
    private const int ItemSize = 24;
    private const int ItemStatusOffset = 8;
    private const int ItemValueOffset = 16;

    private readonly bool _ownsQuery;
    private readonly List<(string Instance, double Value)> _samples = new();
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> _nameLookup;
    private IntPtr _query;
    private IntPtr _counter;
    private IntPtr _buffer;
    private int _bufferLength;

    /// <exception cref="Win32Exception">The counter path is not known to this machine.</exception>
    public PdhWildcardCounter(string path)
    {
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException("The PDH item layout is written for 64-bit processes.");

        _nameLookup = _names.GetAlternateLookup<ReadOnlySpan<char>>();
        _ownsQuery = true;
        CheckStatus(PerformanceNativeMethods.PdhOpenQuery(null, IntPtr.Zero, out _query), "PdhOpenQuery");
        try
        {
            CheckStatus(PerformanceNativeMethods.PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out _counter), path);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Adds a counter to a query owned by <see cref="PdhWildcardQuery"/>; the shared query collects the data.</summary>
    internal PdhWildcardCounter(IntPtr sharedQuery, string path)
    {
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException("The PDH item layout is written for 64-bit processes.");

        _nameLookup = _names.GetAlternateLookup<ReadOnlySpan<char>>();
        _ownsQuery = false;
        _query = sharedQuery;
        CheckStatus(PerformanceNativeMethods.PdhAddEnglishCounterW(_query, path, IntPtr.Zero, out _counter), path);
    }

    /// <summary>
    /// Collects once and returns every instance with a valid value. The first collect of a rate counter has no
    /// previous sample, so it returns an empty list. Any PDH failure also returns an empty list. The returned list
    /// is reused by the next call: read it before collecting again.
    /// </summary>
    public IReadOnlyList<(string Instance, double Value)> Collect()
    {
        _samples.Clear();
        if (_query == IntPtr.Zero || _counter == IntPtr.Zero) return _samples;
        if (_ownsQuery && PerformanceNativeMethods.PdhCollectQueryData(_query) != PerformanceNativeMethods.PdhSuccess) return _samples;

        ReadFormatted();
        return _samples;
    }

    /// <summary>Reads the last collected data of a counter that shares its query (see <see cref="PdhWildcardQuery"/>).</summary>
    internal IReadOnlyList<(string Instance, double Value)> ReadCollected()
    {
        _samples.Clear();
        if (_counter == IntPtr.Zero) return _samples;

        ReadFormatted();
        return _samples;
    }

    public void Dispose()
    {
        if (_ownsQuery && _query != IntPtr.Zero)
        {
            PerformanceNativeMethods.PdhCloseQuery(_query);
        }
        _query = IntPtr.Zero;
        _counter = IntPtr.Zero;

        if (_buffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
            _bufferLength = 0;
        }
        _samples.Clear();
        _names.Clear();
    }

    private void ReadFormatted()
    {
        uint size = 0;
        uint count = 0;
        uint status = PerformanceNativeMethods.PdhGetFormattedCounterArrayW(
            _counter, PerformanceNativeMethods.PdhFmtDouble, ref size, ref count, IntPtr.Zero);
        if (status != PerformanceNativeMethods.PdhMoreData || size == 0) return;

        EnsureBuffer((int)size);
        uint bufferSize = (uint)_bufferLength;
        status = PerformanceNativeMethods.PdhGetFormattedCounterArrayW(
            _counter, PerformanceNativeMethods.PdhFmtDouble, ref bufferSize, ref count, _buffer);
        if (status != PerformanceNativeMethods.PdhSuccess) return;

        ReadItems(count);
    }

    private void EnsureBuffer(int required)
    {
        if (_buffer != IntPtr.Zero && _bufferLength >= required) return;
        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
        _buffer = Marshal.AllocHGlobal(required);
        _bufferLength = required;
    }

    private unsafe void ReadItems(uint count)
    {
        int itemCount = (int)count;
        for (int i = 0; i < itemCount; i++)
        {
            IntPtr item = _buffer + i * ItemSize;
            uint itemStatus = unchecked((uint)Marshal.ReadInt32(item, ItemStatusOffset));
            if (itemStatus is not (CstatusValidData or CstatusNewData)) continue;

            IntPtr name = Marshal.ReadIntPtr(item);
            double value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, ItemValueOffset));
            if (name == IntPtr.Zero || !double.IsFinite(value)) continue;

            // The item name points into the native buffer and is null-terminated. Read it as a span and reuse the
            // cached string, so a sample does not allocate a string per instance.
            char* chars = (char*)name;
            int length = 0;
            while (chars[length] != '\0') length++;
            _samples.Add((CachedName(new ReadOnlySpan<char>(chars, length)), value));
        }
    }

    private string CachedName(ReadOnlySpan<char> name)
    {
        if (_nameLookup.TryGetValue(name, out string? existing)) return existing;
        string created = new(name);
        _names.TryAdd(created, created);
        return created;
    }

    internal static void CheckStatus(uint status, string operation)
    {
        if (status != PerformanceNativeMethods.PdhSuccess)
            throw new Win32Exception((int)status, $"{operation} failed (PDH status 0x{status:X8}).");
    }
}

/// <summary>
/// One PDH query holding several wildcard counters. A single collect updates every counter, so the GPU sampler reads
/// the GPU Engine and GPU Adapter Memory counters with one collect per sample instead of two.
/// </summary>
internal sealed class PdhWildcardQuery : IDisposable
{
    private IntPtr _query;
    private PdhWildcardCounter[] _counters = Array.Empty<PdhWildcardCounter>();

    /// <exception cref="Win32Exception">One of the counter paths is not known to this machine.</exception>
    public PdhWildcardQuery(params string[] paths)
    {
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException("The PDH item layout is written for 64-bit processes.");

        PdhWildcardCounter.CheckStatus(PerformanceNativeMethods.PdhOpenQuery(null, IntPtr.Zero, out _query), "PdhOpenQuery");
        var counters = new List<PdhWildcardCounter>(paths.Length);
        try
        {
            foreach (string path in paths) counters.Add(new PdhWildcardCounter(_query, path));
            _counters = counters.ToArray();
        }
        catch
        {
            foreach (PdhWildcardCounter counter in counters) counter.Dispose();
            if (_query != IntPtr.Zero)
            {
                PerformanceNativeMethods.PdhCloseQuery(_query);
                _query = IntPtr.Zero;
            }
            throw;
        }
    }

    public int Count => _counters.Length;

    /// <summary>Collects every counter of the query once. False when PDH could not collect.</summary>
    public bool Collect() => _query != IntPtr.Zero && PerformanceNativeMethods.PdhCollectQueryData(_query) == PerformanceNativeMethods.PdhSuccess;

    /// <summary>Samples of the last collect for the counter at <paramref name="index"/>; the list is reused by the next call.</summary>
    public IReadOnlyList<(string Instance, double Value)> Samples(int index) => _counters[index].ReadCollected();

    public void Dispose()
    {
        foreach (PdhWildcardCounter counter in _counters) counter.Dispose();
        _counters = Array.Empty<PdhWildcardCounter>();
        if (_query != IntPtr.Zero)
        {
            PerformanceNativeMethods.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }
}
