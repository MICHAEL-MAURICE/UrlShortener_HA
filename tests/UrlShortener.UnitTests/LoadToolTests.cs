using UrlShortener.LoadTest;

namespace UrlShortener.UnitTests;

/// <summary>The benchmark numbers are only as good as the tool's math: histogram accuracy, merging, rate profiles.</summary>
public class LoadToolTests
{
    [Fact]
    public void Histogram_percentiles_are_within_0_1_percent()
    {
        var h = new Histogram();
        for (var us = 1; us <= 100_000; us++) h.Record(us); // uniform 1 µs .. 100 ms
        Assert.InRange(h.PercentileMs(0.5), 49.95, 50.06);
        Assert.InRange(h.PercentileMs(0.99), 98.9, 99.1);
        Assert.InRange(h.PercentileMs(0.999), 99.8, 100.0);
        Assert.Equal(100.0, h.MaxMicros / 1000.0);
        Assert.InRange(h.MeanMs(), 49.9, 50.1);
    }

    [Fact]
    public void Histogram_merge_and_csv_round_trip_are_exact()
    {
        var a = new Histogram();
        var b = new Histogram();
        for (var i = 0; i < 1000; i++) { a.Record(500 + i); b.Record(5_000_000 + i * 1000); }
        var merged = new Histogram();
        merged.Add(Histogram.FromCsv(a.ToCsv()));
        merged.Add(Histogram.FromCsv(b.ToCsv()));
        Assert.Equal(2000, merged.Count);
        Assert.InRange(merged.PercentileMs(0.25), 0.998, 1.0);   // 500th of 2000 values = 999 µs
        Assert.InRange(merged.PercentileMs(0.75), 5490, 5510);
    }

    [Fact]
    public void Profile_integral_matches_constant_ramp_and_step_rates()
    {
        var constant = new Profile([new Stage(10, 1000)], 1000);
        Assert.Equal(10_000, constant.Integral(10), 3);
        var ramp = new Profile([new Stage(10, 1000)]);                       // 0 → 1000 over 10 s
        Assert.Equal(5_000, ramp.Integral(10), 3);
        Assert.Equal(1_250, ramp.Integral(5), 3);
        var step = new Profile([new Stage(5, 100), new Stage(0, 1000), new Stage(5, 1000)], 100);
        Assert.Equal(500 + 5_000, step.Integral(10), 3);
        Assert.Equal(1000, step.ValueAt(7), 3);
    }

    [Fact]
    public void Viral_share_and_zipf_skew_are_respected()
    {
        var codes = Enumerable.Range(0, 1000).Select(i => $"c{i}").ToArray();
        var rng = new Random(1);
        var viral = new KeyChooser(codes, "uniform", 1, 0.9);
        var hits = Enumerable.Range(0, 100_000).Count(_ => viral.NextIndex(rng) == 0);
        Assert.InRange(hits / 100_000.0, 0.89, 0.91);
        var zipf = new KeyChooser(codes, "zipf", 1.0, 0);
        var top = Enumerable.Range(0, 100_000).Count(_ => zipf.NextIndex(rng) < 10);
        Assert.InRange(top / 100_000.0, 0.36, 0.40);                        // H(10)/H(1000) ≈ 0.39 for s = 1
    }
}
