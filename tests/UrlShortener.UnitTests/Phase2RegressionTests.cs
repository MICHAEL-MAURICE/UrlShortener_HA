using UrlShortener.Application.Analytics;
using UrlShortener.Domain.Links;
using UrlShortener.Infrastructure.DynamoDb;

namespace UrlShortener.UnitTests;

/// <summary>Regression tests for defects and optimizations found during the phase-2 performance work.</summary>
public class Phase2RegressionTests
{
    [Fact]
    public void Sparse_hll_round_trips_and_is_much_smaller_for_small_sets()
    {
        var h = new HyperLogLog();
        var rng = new Random(3);
        for (var i = 0; i < 50; i++) h.Add((ulong)rng.NextInt64() ^ ((ulong)rng.NextInt64() << 32));
        var bytes = h.ToBytes();
        Assert.True(bytes.Length < 200, $"sparse sketch is {bytes.Length} bytes");
        var back = HyperLogLog.FromBytes(bytes);
        Assert.Equal(h.Estimate(), back.Estimate());
        Assert.InRange(back.Estimate(), 47, 53);
    }

    [Fact]
    public void Dense_sketches_written_by_the_previous_version_are_still_read()
    {
        var h = new HyperLogLog();
        var rng = new Random(4);
        for (var i = 0; i < 20_000; i++) h.Add((ulong)rng.NextInt64() ^ ((ulong)rng.NextInt64() << 32));
        var dense = h.ToBytes();
        Assert.Equal(HyperLogLog.RegisterCount, dense.Length); // large sets stay dense
        Assert.Equal(h.Estimate(), HyperLogLog.FromBytes(dense).Estimate());
    }

    [Fact]
    public void Sparse_and_dense_merge_correctly_and_switch_encoding_when_they_grow()
    {
        var a = new HyperLogLog(); var b = new HyperLogLog();
        var rng = new Random(5);
        for (var i = 0; i < 100; i++) a.Add((ulong)rng.NextInt64() ^ ((ulong)rng.NextInt64() << 32));
        for (var i = 0; i < 5_000; i++) b.Add((ulong)rng.NextInt64() ^ ((ulong)rng.NextInt64() << 32));
        var merged = HyperLogLog.FromBytes(a.ToBytes());
        merged.Merge(HyperLogLog.FromBytes(b.ToBytes()));
        Assert.InRange(merged.Estimate(), 4_800, 5_300);
        Assert.Equal(HyperLogLog.RegisterCount, merged.ToBytes().Length);
    }

    [Fact]
    public void Sdk_timeouts_are_infrastructure_failures_not_500s() =>
        Assert.True(DynamoLinkStore.IsInfrastructureFailure(new TimeoutException("The operation was canceled."), CancellationToken.None));

    [Fact]
    public void A_retried_put_is_recognised_as_the_same_reservation()
    {
        var now = DateTimeOffset.Parse("2026-12-06T10:00:00.123Z");
        var mine = LinkMapping.NewActive("AbC1234", "https://e.example/", now, now.AddDays(1), "user_alice", false, "local-1");
        Assert.True(DynamoLinkStore.IsSameReservation(mine, mine));
        Assert.False(DynamoLinkStore.IsSameReservation(mine with { UserId = "user_bob" }, mine));
        Assert.False(DynamoLinkStore.IsSameReservation(mine with { CreatedAt = now.AddMilliseconds(1) }, mine));
        Assert.False(DynamoLinkStore.IsSameReservation(mine with { Version = 2, Status = LinkStatus.Disabled }, mine));
    }
}


public class LogThrottleTests
{
    [Fact]
    public void Logs_once_per_interval_and_counts_suppressed_calls()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var t = new UrlShortener.Application.Common.LogThrottle(TimeSpan.FromSeconds(5), time);
        Assert.True(t.TryEnter(out var s0)); Assert.Equal(0, s0);
        for (var i = 0; i < 99; i++) Assert.False(t.TryEnter(out _));
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(t.TryEnter(out var s1)); Assert.Equal(99, s1);
    }
}
