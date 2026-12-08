using System.Globalization;
using System.Text.Json.Serialization;

namespace UrlShortener.LoadTest;

/// <summary>One stage of a ramping profile: ramp linearly from the previous target to Target over Duration.</summary>
public sealed record Stage(double DurationSeconds, double Target);

public sealed class RunOptions
{
    public string Scenario { get; set; } = "adhoc";
    public string RunId { get; set; } = "";
    public string Mode { get; set; } = "open";             // open (arrival rate) | closed (virtual users)
    public string Target { get; set; } = "http://localhost:8080";
    public string Api { get; set; } = "http://localhost:8080";
    public string ApiKey { get; set; } = "dev-key-loadtest";
    public double Rate { get; set; } = 1000;               // open loop: requests/s (summed over generators)
    public int Vus { get; set; } = 64;                     // closed loop
    public double DurationSeconds { get; set; } = 30;
    public double RampUpSeconds { get; set; }
    public double RampDownSeconds { get; set; }
    public double WarmupSeconds { get; set; } = 5;         // run at the first stage's target first; excluded from all statistics
    public int MinThreads { get; set; } = 128;
    public int Prewarm { get; set; }                       // GET every dataset code N times before measuring (warm caches)             // pre-sized thread pool (avoids hill-climbing ramp at start)
    public string? StagesSpec { get; set; }                // "10s:1000,30s:1000,10s:5000"
    public double WriteFraction { get; set; } = 1.0 / 101; // 100:1 reads:writes
    public string Distribution { get; set; } = "zipf";     // zipf | uniform
    public double ZipfS { get; set; } = 1.0;
    public double HotKeyShare { get; set; }                // share of reads aimed at dataset[0] (viral)
    public string? Dataset { get; set; }                   // file with one code per line
    public int CreateLinks { get; set; }                   // create N links through the API first (when no dataset)
    public int DatasetLimit { get; set; }
    public int ClientIps { get; set; } = 4096;             // distinct simulated visitors (edge emulator header)
    public int MaxInflight { get; set; } = 20000;          // open loop: beyond this, iterations are dropped (counted)
    public int MaxConnections { get; set; } = 2048;
    public double TimeoutSeconds { get; set; } = 5;
    public int GeneratorIndex { get; set; }
    public int GeneratorCount { get; set; } = 1;
    public string[] Metrics { get; set; } = [];            // origin /metrics endpoints for server-side layer counts
    public string? EdgeStats { get; set; }                 // e.g. http://localhost:8080/_edge/stats
    public string Out { get; set; } = "results/adhoc";
    public double MaxP95Ms { get; set; } = 100;            // thresholds → exit code 2 on violation
    public double MaxP99Ms { get; set; } = 250;
    public double MaxErrorRate { get; set; } = 0.001;
    public double MinAchievedRatio { get; set; } = 0.95;   // achieved/offered (open loop)
    public bool ExpectAllFound { get; set; } = true;       // 404 on a dataset code = correctness error

    [JsonIgnore]
    public List<Stage> Stages { get; set; } = [];

    public List<Stage> BuildStages()
    {
        if (!string.IsNullOrWhiteSpace(StagesSpec))
        {
            var spec = StagesSpec.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s =>
            {
                var p = s.Split(':');
                return new Stage(ParseSeconds(p[0]), double.Parse(p[1], CultureInfo.InvariantCulture));
            }).ToList();
            if (WarmupSeconds > 0) spec.Insert(0, new Stage(WarmupSeconds, spec[0].Target));
            return spec;
        }

        var target = Mode == "open" ? Rate : Vus;
        var stages = new List<Stage>();
        if (WarmupSeconds > 0) stages.Add(new Stage(WarmupSeconds, RampUpSeconds > 0 ? Math.Min(target, Math.Max(1, target * 0.1)) : target));
        if (RampUpSeconds > 0) stages.Add(new Stage(RampUpSeconds, target));
        stages.Add(new Stage(DurationSeconds, target));
        if (RampDownSeconds > 0) stages.Add(new Stage(RampDownSeconds, 0));
        return stages;
    }

    public static double ParseSeconds(string v)
    {
        v = v.Trim();
        if (v.EndsWith("ms", StringComparison.Ordinal)) return double.Parse(v[..^2], CultureInfo.InvariantCulture) / 1000;
        if (v.EndsWith('s')) return double.Parse(v[..^1], CultureInfo.InvariantCulture);
        if (v.EndsWith('m')) return double.Parse(v[..^1], CultureInfo.InvariantCulture) * 60;
        if (v.EndsWith('h')) return double.Parse(v[..^1], CultureInfo.InvariantCulture) * 3600;
        return double.Parse(v, CultureInfo.InvariantCulture);
    }

    public static RunOptions Parse(string[] args)
    {
        var o = new RunOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string V() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"missing value for {args[i]}");
            double D() => double.Parse(V(), CultureInfo.InvariantCulture);
            switch (args[i])
            {
                case "--scenario": o.Scenario = V(); break;
                case "--run-id": o.RunId = V(); break;
                case "--mode": o.Mode = V(); break;
                case "--target": o.Target = V().TrimEnd('/'); break;
                case "--api": o.Api = V().TrimEnd('/'); break;
                case "--api-key": o.ApiKey = V(); break;
                case "--rate": o.Rate = D(); break;
                case "--vus": o.Vus = (int)D(); break;
                case "--duration": o.DurationSeconds = ParseSeconds(V()); break;
                case "--ramp-up": o.RampUpSeconds = ParseSeconds(V()); break;
                case "--ramp-down": o.RampDownSeconds = ParseSeconds(V()); break;
                case "--warmup": o.WarmupSeconds = ParseSeconds(V()); break;
                case "--min-threads": o.MinThreads = (int)D(); break;
                case "--prewarm": o.Prewarm = (int)D(); break;
                case "--stages": o.StagesSpec = V(); break;
                case "--write-fraction": o.WriteFraction = D(); break;
                case "--mix":
                    o.WriteFraction = V() switch { "read-only" => 0, "write-only" => 1, "mixed" => 1.0 / 101, var x => throw new ArgumentException($"mix {x}") };
                    break;
                case "--distribution": o.Distribution = V(); break;
                case "--zipf-s": o.ZipfS = D(); break;
                case "--hot-key-share": o.HotKeyShare = D(); break;
                case "--dataset": o.Dataset = V(); break;
                case "--create-links": o.CreateLinks = (int)D(); break;
                case "--dataset-limit": o.DatasetLimit = (int)D(); break;
                case "--client-ips": o.ClientIps = (int)D(); break;
                case "--max-inflight": o.MaxInflight = (int)D(); break;
                case "--max-connections": o.MaxConnections = (int)D(); break;
                case "--timeout": o.TimeoutSeconds = ParseSeconds(V()); break;
                case "--generator-index": o.GeneratorIndex = (int)D(); break;
                case "--generator-count": o.GeneratorCount = (int)D(); break;
                case "--metrics": o.Metrics = V().Split(',', StringSplitOptions.RemoveEmptyEntries); break;
                case "--edge-stats": o.EdgeStats = V(); break;
                case "--out": o.Out = V(); break;
                case "--max-p95-ms": o.MaxP95Ms = D(); break;
                case "--max-p99-ms": o.MaxP99Ms = D(); break;
                case "--max-error-rate": o.MaxErrorRate = D(); break;
                case "--min-achieved-ratio": o.MinAchievedRatio = D(); break;
                case "--allow-404": o.ExpectAllFound = false; break;
                default: throw new ArgumentException($"unknown option {args[i]}");
            }
        }

        if (string.IsNullOrEmpty(o.RunId)) o.RunId = $"{DateTime.UtcNow:yyyyMMddTHHmmssZ}-{o.Scenario}-g{o.GeneratorIndex}";
        o.Stages = o.BuildStages();
        return o;
    }
}
