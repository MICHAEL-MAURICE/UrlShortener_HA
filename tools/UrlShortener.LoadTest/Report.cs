using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UrlShortener.LoadTest;

public sealed record Latency(double P50, double P90, double P95, double P99, double P999, double Max, double Mean, long Count)
{
    public static Latency Of(Histogram h) => new(Round(h.PercentileMs(0.5)), Round(h.PercentileMs(0.9)), Round(h.PercentileMs(0.95)),
        Round(h.PercentileMs(0.99)), Round(h.PercentileMs(0.999)), Round(h.MaxMicros / 1000.0), Round(h.MeanMs()), h.Count);

    private static double Round(double v) => Math.Round(v, 3);
}

public sealed record Verdict(bool Pass, List<string> Failures);

public sealed record Summary(
    string RunId, string Scenario, DateTime GeneratedAtUtc, RunOptions Config, int DatasetSize,
    double DurationSeconds, long Offered, long Completed, long Dropped, long Reads, long Writes,
    double OfferedRps, double AchievedRps, double SuccessRps, double RedirectsPerSecond, double WritesPerSecond,
    double ErrorRate, double TimeoutRate, long NotFoundOnValidCodes, long MaxInflight,
    Dictionary<string, long> Outcomes, Dictionary<string, long> StatusCodes,
    Latency ReadLatencyMs, Latency ReadServiceTimeMs, Latency WriteLatencyMs,
    double GeneratorCpuPercent, double LateDispatchMaxMs, double WarmupSeconds, long WarmupRequests, Latency WarmupLatencyMs,
    Dictionary<string, double> ServerCounters, double? EdgeHitRatio, long EdgeHits, long EdgeMisses,
    Verdict Verdict);

public static class Report
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static Summary Build(RunOptions o, RunResult r, RunResult warm, Dictionary<string, double> before, Dictionary<string, double> after,
        (long Hits, long Misses)? edgeBefore, (long Hits, long Misses)? edgeAfter, double genCpu, int dataset)
    {
        var outcomes = Enum.GetValues<Outcome>().ToDictionary(e => e.ToString(), e => r.Outcomes[(int)e]);
        var completed = r.Outcomes.Sum();
        var redirects = r.StatusCodes.GetValueOrDefault(302);
        var creates = r.StatusCodes.GetValueOrDefault(201);
        var notFound = r.StatusCodes.GetValueOrDefault(404);
        var timeouts = r.Outcomes[(int)Outcome.Timeout];
        var errors = completed - redirects - creates - (o.ExpectAllFound ? 0 : notFound);
        var d = r.ElapsedSeconds;
        var server = after.ToDictionary(kv => kv.Key, kv => kv.Value - before.GetValueOrDefault(kv.Key));
        long hits = 0, misses = 0;
        if (edgeBefore is { } eb && edgeAfter is { } ea) { hits = ea.Hits - eb.Hits; misses = ea.Misses - eb.Misses; }

        var read = Latency.Of(r.ReadLatency);
        var write = Latency.Of(r.WriteLatency);
        var errorRate = completed == 0 ? 0 : (double)errors / completed;
        var achieved = completed / d;
        var failures = new List<string>();
        if (read.Count > 0 && read.P95 > o.MaxP95Ms) failures.Add($"read p95 {read.P95} ms > {o.MaxP95Ms}");
        if (read.Count > 0 && read.P99 > o.MaxP99Ms) failures.Add($"read p99 {read.P99} ms > {o.MaxP99Ms}");
        if (errorRate > o.MaxErrorRate) failures.Add($"error rate {errorRate:P3} > {o.MaxErrorRate:P3}");
        if (o.ExpectAllFound && notFound > 0) failures.Add($"{notFound} × 404 for codes that exist (correctness)");
        if (o.Mode == "open" && r.Offered > 0 && (double)(completed) / r.Offered < o.MinAchievedRatio)
            failures.Add($"achieved {(double)completed / r.Offered:P1} of offered < {o.MinAchievedRatio:P0} (dropped {r.Dropped})");

        return new Summary(o.RunId, o.Scenario, DateTime.UtcNow, o, dataset, d, r.Offered, completed, r.Dropped, r.Reads, r.Writes,
            Math.Round(r.Offered / d, 1), Math.Round(achieved, 1), Math.Round((redirects + creates) / d, 1),
            Math.Round(redirects / d, 1), Math.Round(creates / d, 1), Math.Round(errorRate, 6),
            Math.Round(completed == 0 ? 0 : (double)timeouts / completed, 6), o.ExpectAllFound ? notFound : 0,
            r.Timeline.Max(s => s.MaxInflight), outcomes,
            r.StatusCodes.OrderBy(k => k.Key).ToDictionary(k => k.Key.ToString(CultureInfo.InvariantCulture), k => k.Value),
            read, Latency.Of(r.ReadServiceTime), write, Math.Round(genCpu, 1), Math.Round(r.LateDispatchMicrosMax / 1000.0, 2),
            o.WarmupSeconds, warm.Outcomes.Sum(), Latency.Of(warm.ReadLatency),
            server, hits + misses > 0 ? Math.Round((double)hits / (hits + misses), 4) : null, hits, misses,
            new Verdict(failures.Count == 0, failures));
    }

    public static string Timeline(RunResult r)
    {
        var sb = new StringBuilder("second,offered,dropped,reads,writes,ok,not_found,errors,timeouts,status_429,status_5xx,max_inflight,p50_ms,p95_ms,p99_ms,max_ms\n");
        for (var i = 0; i < r.Timeline.Length; i++)
        {
            var s = r.Timeline[i];
            if (s.Offered == 0 && s.Reads == 0 && s.Writes == 0) continue;
            sb.Append(CultureInfo.InvariantCulture, $"{i},{s.Offered},{s.Dropped},{s.Reads},{s.Writes},{s.Ok},{s.NotFound},{s.Errors},{s.Timeouts},{s.Status429},{s.Status5xx},{s.MaxInflight},")
              .Append(CultureInfo.InvariantCulture, $"{s.Latency.PercentileMs(0.5):0.###},{s.Latency.PercentileMs(0.95):0.###},{s.Latency.PercentileMs(0.99):0.###},{s.Latency.MaxMicros / 1000.0:0.###}\n");
        }

        return sb.ToString();
    }

    public static void Print(Summary s)
    {
        Console.WriteLine($"  offered {s.OfferedRps:0} rps → achieved {s.AchievedRps:0} rps (redirects {s.RedirectsPerSecond:0}/s, writes {s.WritesPerSecond:0}/s), dropped {s.Dropped}, max in-flight {s.MaxInflight}");
        Console.WriteLine($"  read latency  p50 {s.ReadLatencyMs.P50} p90 {s.ReadLatencyMs.P90} p95 {s.ReadLatencyMs.P95} p99 {s.ReadLatencyMs.P99} p99.9 {s.ReadLatencyMs.P999} max {s.ReadLatencyMs.Max} ms");
        if (s.WriteLatencyMs.Count > 0)
            Console.WriteLine($"  write latency p50 {s.WriteLatencyMs.P50} p95 {s.WriteLatencyMs.P95} p99 {s.WriteLatencyMs.P99} max {s.WriteLatencyMs.Max} ms");
        Console.WriteLine($"  status {string.Join(", ", s.StatusCodes.Select(kv => $"{kv.Key}={kv.Value}"))}  error_rate {s.ErrorRate:P3}  generator_cpu {s.GeneratorCpuPercent}%  late_dispatch_max {s.LateDispatchMaxMs} ms");
        if (s.EdgeHitRatio is { } h) Console.WriteLine($"  edge hit ratio {h:P1}");
        var layers = s.ServerCounters.Where(kv => kv.Key.StartsWith("redirect.", StringComparison.Ordinal) && kv.Value > 0).Select(kv => $"{kv.Key[9..]}={kv.Value:0}");
        if (layers.Any()) Console.WriteLine($"  origin layers {string.Join(", ", layers)}");
        Console.WriteLine($"  verdict: {(s.Verdict.Pass ? "PASS" : "FAIL — " + string.Join("; ", s.Verdict.Failures))}");
    }
}
