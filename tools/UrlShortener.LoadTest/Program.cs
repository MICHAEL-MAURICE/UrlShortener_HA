using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using UrlShortener.LoadTest;

// URL shortener benchmark tool.
//   run      HTTP load (open loop: --rate, closed loop: --mode closed --vus). See RunOptions for all flags.
//   seed     bulk-load N active mappings straight into DynamoDB (large datasets without the API's quota/latency)
//   produce  publish N synthetic click events to Kafka (isolated analytics-worker benchmarks)
//   merge    combine result directories from distributed generators
var command = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "run";
var rest = command == "run" && (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal)) ? args : args[1..];
return command switch
{
    "run" => await RunCommand.Execute(RunOptions.Parse(rest)),
    "seed" => await Tools.Seed(rest),
    "produce" => await Tools.Produce(rest),
    "merge" => Tools.Merge(rest),
    _ => throw new ArgumentException($"unknown command {command}"),
};

static class RunCommand
{
    public static async Task<int> Execute(RunOptions o)
    {
        Directory.CreateDirectory(o.Out);
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,              // measure the shortener, never the destination site
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = o.MaxConnections,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(3),
        };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("urlshortener-bench/2.0");

        var codes = await LoadDataset(http, o);
        Console.WriteLine($"[{o.RunId}] dataset={codes.Length} mode={o.Mode} stages={string.Join(" → ", o.Stages.Select(s => $"{s.Target}@{s.DurationSeconds}s"))} " +
                          $"write_fraction={o.WriteFraction:0.####} dist={o.Distribution} hot={o.HotKeyShare} target={o.Target} gen={o.GeneratorIndex + 1}/{o.GeneratorCount}");

        if (o.Prewarm > 0)
        {
            var sw = Stopwatch.StartNew();
            using var gate = new SemaphoreSlim(64);
            for (var pass = 0; pass < o.Prewarm; pass++)
            {
                await Task.WhenAll(codes.Select(async c =>
                {
                    await gate.WaitAsync();
                    try { using var _ = await http.GetAsync($"{o.Target}/{c}"); } catch (HttpRequestException) { } finally { gate.Release(); }
                }));
            }

            Console.WriteLine($"prewarmed {codes.Length} codes × {o.Prewarm} in {sw.Elapsed.TotalSeconds:0.0}s");
        }

        var serverBefore = await Scrape.Server(http, o.Metrics);
        var edgeBefore = await Scrape.Edge(http, o.EdgeStats);
        var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var runner = new Runner(o, http, codes);
        var result = await runner.RunAsync();
        var genCpuPct = (Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalSeconds / wall.Elapsed.TotalSeconds * 100;
        var serverAfter = await Scrape.Server(http, o.Metrics);
        var edgeAfter = await Scrape.Edge(http, o.EdgeStats);

        var summary = Report.Build(o, result, runner.Warmup, serverBefore, serverAfter, edgeBefore, edgeAfter, genCpuPct, codes.Length);
        await File.WriteAllTextAsync(Path.Combine(o.Out, "summary.json"), JsonSerializer.Serialize(summary, Report.Json));
        await File.WriteAllTextAsync(Path.Combine(o.Out, "histogram-read.csv"), result.ReadLatency.ToCsv());
        await File.WriteAllTextAsync(Path.Combine(o.Out, "histogram-read-service.csv"), result.ReadServiceTime.ToCsv());
        await File.WriteAllTextAsync(Path.Combine(o.Out, "histogram-write.csv"), result.WriteLatency.ToCsv());
        await File.WriteAllTextAsync(Path.Combine(o.Out, "timeline.csv"), Report.Timeline(result));
        Report.Print(summary);
        return summary.Verdict.Pass ? 0 : 2;
    }

    private static async Task<string[]> LoadDataset(HttpClient http, RunOptions o)
    {
        List<string> codes;
        if (o.Dataset is not null)
        {
            codes = (await File.ReadAllLinesAsync(o.Dataset)).Where(l => l.Length > 0).ToList();
        }
        else
        {
            var n = Math.Max(1, o.CreateLinks);
            codes = new List<string>(n);
            Console.WriteLine($"creating {n} links through {o.Api} ...");
            using var gate = new SemaphoreSlim(32);
            await Task.WhenAll(Enumerable.Range(0, n).Select(async i =>
            {
                await gate.WaitAsync();
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{o.Api}/api/v1/shorten")
                    {
                        Content = JsonContent.Create(new Dictionary<string, object> { ["long_url"] = $"https://example.com/bench/{i}" }),
                    };
                    req.Headers.Authorization = new("Bearer", o.ApiKey);
                    using var resp = await http.SendAsync(req);
                    if (resp.StatusCode != HttpStatusCode.Created) throw new InvalidOperationException($"create failed {(int)resp.StatusCode}");
                    var code = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("short_code").GetString()!;
                    lock (codes) codes.Add(code);
                }
                finally { gate.Release(); }
            }));
            await File.WriteAllLinesAsync(Path.Combine(o.Out, "dataset.txt"), codes);
        }

        if (o.DatasetLimit > 0) codes = codes.Take(o.DatasetLimit).ToList();
        return codes.ToArray();
    }
}

static class Scrape
{
    /// <summary>Sums Prometheus counters across all given /metrics endpoints (one per replica).</summary>
    public static async Task<Dictionary<string, double>> Server(HttpClient http, string[] urls)
    {
        var totals = new Dictionary<string, double>();
        foreach (var url in urls)
        {
            try
            {
                foreach (var line in (await http.GetStringAsync(url)).Split('\n'))
                {
                    string? key = null;
                    if (line.StartsWith("urlshortener_redirect_requests_total{", StringComparison.Ordinal))
                        key = $"redirect.{Label(line, "outcome")}@{Label(line, "layer")}";
                    else if (line.StartsWith("urlshortener_cache_lookups_total{", StringComparison.Ordinal))
                        key = $"cache.{Label(line, "layer")}.{Label(line, "result")}";
                    else if (line.StartsWith("urlshortener_clicks_published_total", StringComparison.Ordinal)) key = "clicks.published";
                    else if (line.StartsWith("urlshortener_clicks_dropped_total", StringComparison.Ordinal)) key = $"clicks.dropped.{Label(line, "reason")}";
                    else if (line.StartsWith("urlshortener_cache_coalesced_total", StringComparison.Ordinal)) key = "cache.coalesced";
                    else if (line.StartsWith("urlshortener_datastore_bulkhead_rejections_total", StringComparison.Ordinal)) key = "datastore.bulkhead_rejections";
                    if (key is null) continue;
                    var v = double.Parse(line[(line.LastIndexOf('}') is var b and >= 0 ? b + 1 : line.IndexOf(' '))..].Trim().Split(' ')[0], CultureInfo.InvariantCulture);
                    totals[key] = totals.GetValueOrDefault(key) + v;
                }
            }
            catch (HttpRequestException) { }
        }

        return totals;
    }

    public static async Task<(long Hits, long Misses)?> Edge(HttpClient http, string? url)
    {
        if (url is null) return null;
        try
        {
            var j = await http.GetFromJsonAsync<JsonElement>(url);
            return (j.GetProperty("hits").GetInt64(), j.GetProperty("misses").GetInt64());
        }
        catch (Exception) { return null; }
    }

    private static string Label(string line, string name)
    {
        var i = line.IndexOf(name + "=\"", StringComparison.Ordinal);
        if (i < 0) return "?";
        i += name.Length + 2;
        return line[i..line.IndexOf('"', i)];
    }
}
