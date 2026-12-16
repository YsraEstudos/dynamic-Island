using Xunit;

// Timing-sensitive Connect/input/pipe tests share machine resources with the rest of the suite; running test
// collections sequentially keeps their deadlines deterministic (parallel runs flake on loaded machines).
[assembly: CollectionBehavior(DisableTestParallelization = true)]
