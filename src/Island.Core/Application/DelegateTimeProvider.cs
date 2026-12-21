namespace Island.Core.Application;

/// <summary>
/// Adapts a legacy clock delegate to <see cref="TimeProvider"/> so classes can keep their
/// <c>Func&lt;DateTime&gt;</c>/<c>Func&lt;DateTimeOffset&gt;</c> overloads while sharing one clock abstraction.
/// The delegate is exposed as UTC with a UTC local zone, so <see cref="TimeProvider.GetLocalNow"/> keeps the
/// delegate's wall-clock date/time and compares the same instant.
/// </summary>
internal sealed class DelegateTimeProvider : TimeProvider
{
    private readonly Func<DateTimeOffset> _now;

    private DelegateTimeProvider(Func<DateTimeOffset> now) => _now = now;

    /// <summary>Wraps a local wall-clock delegate (same meaning as <see cref="DateTime.Now"/>).</summary>
    public static TimeProvider FromLocalClock(Func<DateTime> clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new DelegateTimeProvider(() =>
        {
            DateTime value = clock();
            return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), TimeSpan.Zero);
        });
    }

    /// <summary>Wraps an offset clock delegate (same meaning as <see cref="DateTimeOffset.Now"/>).</summary>
    public static TimeProvider FromOffsetClock(Func<DateTimeOffset> clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new DelegateTimeProvider(() => clock().ToUniversalTime());
    }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => _now();
}
