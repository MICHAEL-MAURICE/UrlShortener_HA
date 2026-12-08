namespace UrlShortener.LoadTest;

/// <summary>Key popularity: uniform, Zipf(s) via inverse CDF, plus an optional single viral key.</summary>
public sealed class KeyChooser
{
    private readonly string[] _codes;
    private readonly double[]? _cdf;
    private readonly double _hotShare;

    public KeyChooser(string[] codes, string distribution, double zipfS, double hotShare)
    {
        _codes = codes;
        _hotShare = hotShare;
        if (distribution == "zipf")
        {
            _cdf = new double[codes.Length];
            double sum = 0;
            for (var i = 0; i < codes.Length; i++) { sum += 1.0 / Math.Pow(i + 1, zipfS); _cdf[i] = sum; }
            for (var i = 0; i < codes.Length; i++) _cdf[i] /= sum;
        }
    }

    public string Next(Random rng) => _codes[NextIndex(rng)];

    public int NextIndex(Random rng)
    {
        if (_hotShare > 0 && rng.NextDouble() < _hotShare) return 0;
        if (_cdf is null) return rng.Next(_codes.Length);
        var idx = Array.BinarySearch(_cdf, rng.NextDouble());
        return Math.Min(_codes.Length - 1, idx < 0 ? ~idx : idx);
    }
}

/// <summary>Piecewise-linear profile (rate or VUs) over time.</summary>
public sealed class Profile(IReadOnlyList<Stage> stages, double initial = 0)
{
    public double TotalSeconds { get; } = stages.Sum(s => s.DurationSeconds);

    public double ValueAt(double t)
    {
        var start = 0.0;
        var from = initial;
        foreach (var s in stages)
        {
            if (t < start + s.DurationSeconds)
            {
                return from + (s.Target - from) * ((t - start) / s.DurationSeconds);
            }

            start += s.DurationSeconds;
            from = s.Target;
        }

        return from;
    }

    /// <summary>∫ rate dt from 0 to t (number of arrivals scheduled by time t).</summary>
    public double Integral(double t)
    {
        double acc = 0, start = 0, from = initial;
        foreach (var s in stages)
        {
            if (s.DurationSeconds <= 0)
            {
                from = s.Target; // step change
                continue;
            }

            var end = start + s.DurationSeconds;
            var span = Math.Min(t, end) - start;
            if (span <= 0) break;
            var rateAtSpanEnd = from + (s.Target - from) * (span / s.DurationSeconds);
            acc += (from + rateAtSpanEnd) / 2 * span;
            if (t < end) break;
            start = end;
            from = s.Target;
        }

        return acc;
    }
}
