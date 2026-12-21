namespace Island.Core.Tests;

/// <summary>A clock with one fixed instant and an explicit local time zone; moves only through <see cref="Advance"/>.</summary>
public sealed class FixedTimeProvider : TimeProvider
{
    private readonly TimeZoneInfo _zone;
    private DateTimeOffset _utcNow;

    public FixedTimeProvider(DateTimeOffset utcNow, TimeZoneInfo? zone = null)
    {
        _utcNow = utcNow.ToUniversalTime();
        _zone = zone ?? TimeZoneInfo.Utc;
    }

    public override TimeZoneInfo LocalTimeZone => _zone;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan by) => _utcNow += by;
}
