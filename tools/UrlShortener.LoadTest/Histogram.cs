using System.Globalization;
using System.Text;

namespace UrlShortener.LoadTest;

/// <summary>
/// Log-linear latency histogram in microseconds (HdrHistogram-style, 2 significant decimal digits):
/// values below 2048 µs are exact; above, each power of two is split into 1024 sub-buckets (≤ 0.1 % error).
/// Range 0 .. ~2^38 µs. Thread-safe via Interlocked; mergeable by bucket-wise addition.
/// </summary>
public sealed class Histogram
{
    private const int SubBits = 10;
    private const int Sub = 1 << SubBits;              // 1024
    private const int Linear = 2 * Sub;                // 0..2047 exact
    private const int Magnitudes = 28;
    public const int BucketCount = Linear + Magnitudes * Sub;
    private readonly long[] _counts = new long[BucketCount];
    private long _total;
    private long _max;

    public long Count => Interlocked.Read(ref _total);

    public long MaxMicros => Interlocked.Read(ref _max);

    public void Record(long micros)
    {
        if (micros < 0) micros = 0;
        Interlocked.Increment(ref _counts[Index(micros)]);
        Interlocked.Increment(ref _total);
        long cur;
        while (micros > (cur = Interlocked.Read(ref _max)) && Interlocked.CompareExchange(ref _max, micros, cur) != cur) { }
    }

    public void Add(Histogram other)
    {
        for (var i = 0; i < BucketCount; i++) _counts[i] += other._counts[i];
        _total += other._total;
        _max = Math.Max(_max, other._max);
    }

    public double PercentileMs(double q)
    {
        var total = Count;
        if (total == 0) return 0;
        var rank = (long)Math.Ceiling(q * total);
        long seen = 0;
        for (var i = 0; i < BucketCount; i++)
        {
            seen += _counts[i];
            if (seen >= rank) return Math.Min(UpperBound(i), MaxMicros) / 1000.0;
        }

        return MaxMicros / 1000.0;
    }

    public double MeanMs()
    {
        double sum = 0;
        long n = 0;
        for (var i = 0; i < BucketCount; i++)
        {
            if (_counts[i] == 0) continue;
            sum += _counts[i] * (double)(LowerBound(i) + UpperBound(i)) / 2;
            n += _counts[i];
        }

        return n == 0 ? 0 : sum / n / 1000.0;
    }

    /// <summary>CSV: upper_bound_us,count,cumulative_fraction (non-empty buckets only).</summary>
    public string ToCsv()
    {
        var sb = new StringBuilder("upper_bound_us,count,cumulative_fraction\n");
        long seen = 0;
        var total = Math.Max(1, Count);
        for (var i = 0; i < BucketCount; i++)
        {
            if (_counts[i] == 0) continue;
            seen += _counts[i];
            sb.Append(UpperBound(i).ToString(CultureInfo.InvariantCulture)).Append(',').Append(_counts[i]).Append(',')
              .Append(((double)seen / total).ToString("0.000000", CultureInfo.InvariantCulture)).Append('\n');
        }

        return sb.ToString();
    }

    public static Histogram FromCsv(string csv)
    {
        var h = new Histogram();
        foreach (var line in csv.Split('\n').Skip(1))
        {
            var p = line.Split(',');
            if (p.Length < 2 || !long.TryParse(p[0], out var ub) || !long.TryParse(p[1], out var c)) continue;
            var idx = Index(ub);
            h._counts[idx] += c;
            h._total += c;
            h._max = Math.Max(h._max, ub);
        }

        return h;
    }

    private static int Index(long v)
    {
        if (v < Linear) return (int)v;
        var magnitude = 63 - (int)long.LeadingZeroCount(v) - SubBits; // ≥ 1
        var sub = (int)((v >> magnitude) - Sub);                  // 0..1023
        var idx = Linear + (magnitude - 1) * Sub + sub;
        return Math.Min(idx, BucketCount - 1);
    }

    private static long LowerBound(int i)
    {
        if (i < Linear) return i;
        var magnitude = (i - Linear) / Sub + 1;
        var sub = (i - Linear) % Sub;
        return (long)(Sub + sub) << magnitude;
    }

    private static long UpperBound(int i) => i < Linear ? i : LowerBound(i) + (1L << ((i - Linear) / Sub + 1)) - 1;
}
