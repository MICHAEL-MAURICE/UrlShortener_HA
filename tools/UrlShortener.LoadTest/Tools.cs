using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Confluent.Kafka;
using UrlShortener.Domain.Analytics;
using UrlShortener.Domain.Links;
using UrlShortener.Infrastructure;
using UrlShortener.Infrastructure.DynamoDb;
using UrlShortener.Infrastructure.Kafka;

namespace UrlShortener.LoadTest;

public static class Tools
{
    private static Dictionary<string, string> Args(string[] args)
    {
        var d = new Dictionary<string, string>();
        for (var i = 0; i + 1 < args.Length; i += 2) d[args[i].TrimStart('-')] = args[i + 1];
        return d;
    }

    /// <summary>
    /// seed --count N --prefix ds1 [--dynamo http://localhost:8000] [--table url_mappings] [--out codes.txt]
    /// Writes active mappings with the production item format (DynamoLinkStore.ToItem) using BatchWriteItem.
    /// Codes are "{prefix}{i:base36}" — valid alias-shaped codes that never collide with generated ones.
    /// Seeded links bypass the API on purpose: this is test-data generation for large, cold datasets.
    /// </summary>
    public static async Task<int> Seed(string[] args)
    {
        var a = Args(args);
        var count = int.Parse(a.GetValueOrDefault("count", "100000"), CultureInfo.InvariantCulture);
        var prefix = a.GetValueOrDefault("prefix", "ds");
        var outFile = a.GetValueOrDefault("out", $"results/datasets/{prefix}-{count}.txt");
        using var db = DependencyInjection.CreateDynamoClient(new DynamoOptions
        {
            ServiceUrl = a.GetValueOrDefault("dynamo", "http://localhost:8000"), TimeoutMs = 10_000, MaxRetries = 5,
        });
        var table = a.GetValueOrDefault("table", "url_mappings");
        var now = DateTimeOffset.UtcNow;
        var codes = Enumerable.Range(0, count).Select(i => $"{prefix}{ToBase36(i)}").ToArray();
        var sw = Stopwatch.StartNew();
        long written = 0;
        await Parallel.ForEachAsync(codes.Chunk(25), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (chunk, ct) =>
        {
            var request = new BatchWriteItemRequest
            {
                RequestItems = new Dictionary<string, List<WriteRequest>>
                {
                    [table] = chunk.Select(c => new WriteRequest(new PutRequest(DynamoLinkStore.ToItem(
                        LinkMapping.NewActive(c, $"https://example.com/seed/{c}", now, now.AddDays(365), "user_loadtest", true, "seed"))))).ToList(),
                },
            };
            var attempt = 0;
            while (request.RequestItems.Count > 0 && request.RequestItems[table].Count > 0)
            {
                var resp = await db.BatchWriteItemAsync(request, ct);
                var left = resp.UnprocessedItems?.GetValueOrDefault(table)?.Count ?? 0;
                Interlocked.Add(ref written, request.RequestItems[table].Count - left);
                if (left == 0) break;
                request.RequestItems = resp.UnprocessedItems!;
                await Task.Delay(Math.Min(1000, 50 << attempt++), ct);
            }
        });
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
        await File.WriteAllLinesAsync(outFile, codes);
        Console.WriteLine($"seeded {written} mappings in {sw.Elapsed.TotalSeconds:0.0}s ({written / sw.Elapsed.TotalSeconds:0}/s) → {outFile}");
        return 0;
    }

    private static string ToBase36(int v)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (v == 0) return "0";
        var s = "";
        while (v > 0) { s = digits[v % 36] + s; v /= 36; }
        return s;
    }

    /// <summary>
    /// produce --count N [--codes K] [--visitors V] [--kafka localhost:19092] [--topic click-events] [--tag run1]
    /// Publishes synthetic click events (same schema and serializer as production) as fast as the producer allows.
    /// Writes {tag}.json with expected totals so the drain benchmark can verify exact counts.
    /// </summary>
    public static async Task<int> Produce(string[] args)
    {
        var a = Args(args);
        var count = long.Parse(a.GetValueOrDefault("count", "100000"), CultureInfo.InvariantCulture);
        var codes = int.Parse(a.GetValueOrDefault("codes", "1000"), CultureInfo.InvariantCulture);
        var visitors = int.Parse(a.GetValueOrDefault("visitors", "5000"), CultureInfo.InvariantCulture);
        var tag = a.GetValueOrDefault("tag", $"p{DateTime.UtcNow:HHmmss}");
        var topic = a.GetValueOrDefault("topic", "click-events");
        var spread = int.Parse(a.GetValueOrDefault("key-spread", "1"), CultureInfo.InvariantCulture);
        using var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig
        {
            BootstrapServers = a.GetValueOrDefault("kafka", "localhost:19092"),
            Acks = Acks.All, EnableIdempotence = true, LingerMs = 5, CompressionType = CompressionType.Lz4,
            QueueBufferingMaxMessages = 500_000,
        }).Build();
        var rng = new Random(42);
        var now = DateTimeOffset.UtcNow;
        long delivered = 0, failed = 0;
        var sw = Stopwatch.StartNew();
        for (long i = 0; i < count; i++)
        {
            var code = $"{tag}-c{rng.Next(codes)}";
            var e = new ClickEvent($"{tag}-{i}", code, now, "origin", "origin", "203.0.113.0/24", (ulong)rng.Next(visitors) * 0x9E3779B97F4A7C15UL,
                "Mozilla/5.0 (Windows NT 10.0)", "https://news.example/x", "DE", false);
            while (true)
            {
                try
                {
                    producer.Produce(topic, new Message<string, byte[]> { Key = KafkaOptions.PartitionKey(spread, e.ShortCode, e.EventId), Value = ClickEventSerializer.Serialize(e) }, r =>
                    {
                        if (r.Error.IsError) Interlocked.Increment(ref failed); else Interlocked.Increment(ref delivered);
                    });
                    break;
                }
                catch (ProduceException<string, byte[]> ex) when (ex.Error.Code == ErrorCode.Local_QueueFull)
                {
                    producer.Poll(TimeSpan.FromMilliseconds(50));
                }
            }
        }

        producer.Flush(TimeSpan.FromMinutes(2));
        var meta = new { tag, count, delivered, failed, codes, visitors, seconds = sw.Elapsed.TotalSeconds, rate = delivered / sw.Elapsed.TotalSeconds, occurred_at = now };
        Console.WriteLine(JsonSerializer.Serialize(meta));
        if (a.TryGetValue("out", out var outFile))
        {
            await File.WriteAllTextAsync(outFile, JsonSerializer.Serialize(meta));
        }

        return failed == 0 ? 0 : 1;
    }

    /// <summary>merge --inputs dirA,dirB --out dir : sums histograms and counts from distributed generators.</summary>
    public static int Merge(string[] args)
    {
        var a = Args(args);
        var dirs = a["inputs"].Split(',', StringSplitOptions.RemoveEmptyEntries);
        var outDir = a["out"];
        Directory.CreateDirectory(outDir);
        var read = new Histogram();
        var write = new Histogram();
        var summaries = dirs.Select(d => JsonDocument.Parse(File.ReadAllText(Path.Combine(d, "summary.json"))).RootElement).ToList();
        foreach (var d in dirs)
        {
            read.Add(Histogram.FromCsv(File.ReadAllText(Path.Combine(d, "histogram-read.csv"))));
            write.Add(Histogram.FromCsv(File.ReadAllText(Path.Combine(d, "histogram-write.csv"))));
        }

        double Sum(string p) => summaries.Sum(s => s.GetProperty(p).GetDouble());
        var merged = new
        {
            generators = dirs.Length,
            inputs = dirs,
            offered_rps = Sum("offered_rps"),
            achieved_rps = Sum("achieved_rps"),
            redirects_per_second = Sum("redirects_per_second"),
            writes_per_second = Sum("writes_per_second"),
            dropped = Sum("dropped"),
            completed = Sum("completed"),
            error_rate_max = summaries.Max(s => s.GetProperty("error_rate").GetDouble()),
            read_latency_ms = Latency.Of(read),
            write_latency_ms = Latency.Of(write),
            all_pass = summaries.All(s => s.GetProperty("verdict").GetProperty("pass").GetBoolean()),
        };
        File.WriteAllText(Path.Combine(outDir, "merged-summary.json"), JsonSerializer.Serialize(merged, Report.Json));
        File.WriteAllText(Path.Combine(outDir, "histogram-read.csv"), read.ToCsv());
        Console.WriteLine(JsonSerializer.Serialize(merged, Report.Json));
        return 0;
    }
}
