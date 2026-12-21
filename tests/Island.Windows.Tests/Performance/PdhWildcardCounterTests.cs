using Island.Windows.Performance;

namespace Island.Windows.Tests.Performance;

public sealed class PdhWildcardCounterTests
{
    [Fact]
    public void Collect_reads_every_instance_of_a_wildcard_counter()
    {
        using var counter = new PdhWildcardCounter(@"\Processor(*)\% Processor Time");

        // Rate counters need two samples: the first collect only primes them.
        counter.Collect();
        Thread.Sleep(200);
        var samples = counter.Collect();

        Assert.Contains(samples, sample => sample.Instance == "_Total");
        Assert.All(samples, sample => Assert.True(sample.Value >= 0.0));
    }

    [Fact]
    public void An_unknown_counter_path_is_reported_as_an_error()
    {
        Assert.ThrowsAny<Exception>(() => new PdhWildcardCounter(@"\No Such Object(*)\No Such Counter"));
    }

    [Fact]
    public void Collect_reuses_its_sample_list_and_instance_names()
    {
        using var counter = new PdhWildcardCounter(@"\Processor(*)\% Processor Time");
        counter.Collect();
        Thread.Sleep(200);
        IReadOnlyList<(string Instance, double Value)> first = counter.Collect();
        Assert.Contains(first, sample => sample.Instance == "_Total");
        string totalName = first.Single(sample => sample.Instance == "_Total").Instance;

        Thread.Sleep(200);
        IReadOnlyList<(string Instance, double Value)> second = counter.Collect();

        Assert.Same(first, second);
        Assert.Same(totalName, second.Single(sample => sample.Instance == "_Total").Instance);
    }

    [Fact]
    public void A_shared_query_collects_both_counters_at_once()
    {
        using var query = new PdhWildcardQuery(@"\Processor(*)\% Processor Time", @"\Processor(*)\% Idle Time");

        query.Collect();
        Thread.Sleep(200);
        Assert.True(query.Collect());

        Assert.Equal(2, query.Count);
        Assert.Contains(query.Samples(0), sample => sample.Instance == "_Total");
        Assert.Contains(query.Samples(1), sample => sample.Instance == "_Total");
    }
}
