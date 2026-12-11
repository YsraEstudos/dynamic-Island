namespace Island.Windows.Phone;

/// <summary>Exponential retry delay with bounded jitter for the long-lived phone streams.</summary>
internal static class PhoneStreamRetryBackoff
{
    public static TimeSpan GetDelay(int failureAttempt, TimeSpan maximum, double jitter)
    {
        if (failureAttempt < 0) throw new ArgumentOutOfRangeException(nameof(failureAttempt));
        if (maximum <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maximum));
        if (double.IsNaN(jitter) || jitter is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(jitter));

        double exponentialSeconds = Math.Min(maximum.TotalSeconds, Math.Pow(2, Math.Min(failureAttempt, 30)));
        double jitteredSeconds = exponentialSeconds * (0.5 + jitter);
        return TimeSpan.FromSeconds(Math.Min(maximum.TotalSeconds, jitteredSeconds));
    }
}
