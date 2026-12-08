using System.Diagnostics;
using System.Net;
using System.Text;

namespace UrlShortener.LoadTest;

public enum Outcome { Ok3xx, Ok2xx, NotFound, Client4xx, RateLimited, Server5xx, Timeout, TransportError }

/// <summary>Per-second counters and latency histogram for the timeline export.</summary>
public sealed class Second
{
    public readonly Histogram Latency = new();
    public long Offered, Dropped, Reads, Writes, Ok, NotFound, Errors, Timeouts, Status429, Status5xx, MaxInflight;
}

public sealed class RunResult
{
    public readonly Histogram ReadLatency = new();      // from intended start (coordinated-omission corrected in open loop)
    public readonly Histogram WriteLatency = new();
    public readonly Histogram ReadServiceTime = new();  // from actual send
    public readonly long[] Outcomes = new long[Enum.GetValues<Outcome>().Length];
    public readonly Dictionary<int, long> StatusCodes = new();
    public Second[] Timeline = [];
    public long Offered, Dropped, Reads, Writes;
    public long LateDispatchMicrosMax;                   // how far behind schedule the dispatcher ever ran
    public double ElapsedSeconds;
}

/// <summary>
/// Load engine.
/// Open loop: arrivals follow the configured rate profile regardless of how fast the system answers. Every
/// request has an intended start time; latency is measured from that intended time, so queueing inside the
/// generator or the system is included (no coordinated omission). If in-flight requests reach MaxInflight the
/// iteration is dropped and counted (k6 "dropped_iterations" semantics).
/// Closed loop: N virtual users each send the next request when the previous completes (latency from send).
/// </summary>
public sealed class Runner
{
    private readonly RunOptions _o;
    private readonly HttpClient _http;
    private readonly KeyChooser _keys;
    private readonly RunResult _r = new();
    private readonly Uri[] _readUris;      // pre-built: no per-request string concatenation or URI parsing
    private readonly string[] _ipHeaders;  // pre-built simulated visitor addresses
    private readonly Uri _writeUri;
    private long _inflight;
    private long _startTicks;
    private long _measureFromTicks;        // samples with intended time before this belong to the warm-up

    public Runner(RunOptions o, HttpClient http, string[] codes)
    {
        _o = o;
        _http = http;
        _keys = new KeyChooser(codes, o.Distribution, o.ZipfS, o.HotKeyShare);
        _readUris = codes.Select(c => new Uri(o.Target + "/" + c)).ToArray();
        _ipHeaders = Enumerable.Range(0, Math.Max(1, o.ClientIps)).Select(i => $"10.{(i >> 16) & 255}.{(i >> 8) & 255}.{i & 255}").ToArray();
        _writeUri = new Uri(o.Api + "/api/v1/shorten");
        ThreadPool.GetMinThreads(out var w, out var io);
        ThreadPool.SetMinThreads(Math.Max(w, o.MinThreads), Math.Max(io, o.MinThreads));
    }

    public RunResult Warmup { get; } = new();

    public async Task<RunResult> RunAsync()
    {
        var profile = new Profile(_o.Stages, _o.StagesSpec is null && _o.RampUpSeconds == 0 ? _o.Stages[0].Target : 0);
        var seconds = (int)Math.Ceiling(profile.TotalSeconds) + (int)_o.TimeoutSeconds + 2;
        _r.Timeline = Enumerable.Range(0, seconds).Select(_ => new Second()).ToArray();
        _startTicks = Stopwatch.GetTimestamp();
        _measureFromTicks = _startTicks + (long)(_o.WarmupSeconds * Stopwatch.Frequency);
        if (_o.Mode == "open")
        {
            await OpenLoop(profile);
        }
        else
        {
            await ClosedLoop(profile);
        }

        _r.ElapsedSeconds = profile.TotalSeconds - _o.WarmupSeconds;
        return _r;
    }

    private async Task OpenLoop(Profile profile)
    {
        var share = 1.0 / Math.Max(1, _o.GeneratorCount);
        long issued = 0;
        var lastTick = 0.0;
        var dispatcher = new Thread(() =>
        {
            var rng = new Random(17 + _o.GeneratorIndex);
            while (true)
            {
                var now = Elapsed();
                if (now >= profile.TotalSeconds) break;
                var due = (long)(profile.Integral(now) * share);
                var prevT = lastTick;
                var n = due - issued;
                for (long k = 0; k < n; k++)
                {
                    // Spread the arrivals of this tick evenly; latency is measured from this intended time.
                    var intended = prevT + (now - prevT) * (k + 1) / n;
                    var intendedTicks = _startTicks + (long)(intended * Stopwatch.Frequency);
                    var sec = Math.Min((int)intended, _r.Timeline.Length - 1);
                    var measured = intendedTicks >= _measureFromTicks;
                    Interlocked.Increment(ref _r.Timeline[sec].Offered);
                    if (measured) Interlocked.Increment(ref _r.Offered);
                    var late = (long)((now - intended) * 1_000_000);
                    if (late > _r.LateDispatchMicrosMax) _r.LateDispatchMicrosMax = late;
                    if (Interlocked.Read(ref _inflight) >= _o.MaxInflight)
                    {
                        if (measured) Interlocked.Increment(ref _r.Dropped);
                        Interlocked.Increment(ref _r.Timeline[sec].Dropped);
                        continue;
                    }

                    var isWrite = rng.NextDouble() < _o.WriteFraction;
                    var code = isWrite ? -1 : _keys.NextIndex(rng);
                    var ip = rng.Next(_ipHeaders.Length);
                    var inflight = Interlocked.Increment(ref _inflight);
                    UpdateMax(ref _r.Timeline[sec].MaxInflight, inflight);
                    ThreadPool.UnsafeQueueUserWorkItem(_ => _ = Execute(isWrite, code, ip, intendedTicks), null);
                }

                issued = due;
                lastTick = now;
                Thread.Sleep(1);
            }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "dispatcher" };
        dispatcher.Start();
        await Task.Run(dispatcher.Join);
        // drain in-flight requests (bounded by the request timeout)
        var drainDeadline = DateTime.UtcNow.AddSeconds(_o.TimeoutSeconds + 1);
        while (Interlocked.Read(ref _inflight) > 0 && DateTime.UtcNow < drainDeadline) await Task.Delay(50);
    }

    private async Task ClosedLoop(Profile profile)
    {
        var users = new List<Task>();
        var vus = (int)Math.Ceiling(_o.Stages.Max(s => s.Target));
        var share = Math.Max(1, vus / Math.Max(1, _o.GeneratorCount));
        for (var u = 0; u < share; u++)
        {
            var id = u;
            users.Add(Task.Run(async () =>
            {
                var rng = new Random(1000 * (_o.GeneratorIndex + 1) + id);
                while (true)
                {
                    var t = Elapsed();
                    if (t >= profile.TotalSeconds) break;
                    // Ramping VUs: user id is active only while id < current VU target.
                    if (id >= profile.ValueAt(t) / Math.Max(1, _o.GeneratorCount))
                    {
                        await Task.Delay(50);
                        continue;
                    }

                    var sec = Math.Min((int)t, _r.Timeline.Length - 1);
                    if (t >= _o.WarmupSeconds) Interlocked.Increment(ref _r.Offered);
                    Interlocked.Increment(ref _r.Timeline[sec].Offered);
                    var isWrite = rng.NextDouble() < _o.WriteFraction;
                    var inflight = Interlocked.Increment(ref _inflight);
                    UpdateMax(ref _r.Timeline[sec].MaxInflight, inflight);
                    await Execute(isWrite, isWrite ? -1 : _keys.NextIndex(rng), rng.Next(_ipHeaders.Length), Stopwatch.GetTimestamp());
                }
            }));
        }

        await Task.WhenAll(users);
    }

    private async Task Execute(bool isWrite, int code, int ip, long intendedTicks)
    {
        var sendTicks = Stopwatch.GetTimestamp();
        Outcome outcome;
        var status = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(_o.TimeoutSeconds));
        try
        {
            using var req = isWrite
                ? new HttpRequestMessage(HttpMethod.Post, _writeUri)
                {
                    Content = new StringContent($$"""{"long_url":"https://example.com/bench/{{Random.Shared.Next()}}"}""", Encoding.UTF8, "application/json"),
                }
                : new HttpRequestMessage(HttpMethod.Get, _readUris[code]);
            if (isWrite) req.Headers.Authorization = new("Bearer", _o.ApiKey);
            req.Headers.TryAddWithoutValidation("X-Emulator-Client-IP", _ipHeaders[ip]);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            status = (int)resp.StatusCode;
            outcome = status switch
            {
                >= 300 and < 400 => Outcome.Ok3xx,
                >= 200 and < 300 => Outcome.Ok2xx,
                404 => Outcome.NotFound,
                429 => Outcome.RateLimited,
                >= 500 => Outcome.Server5xx,
                _ => Outcome.Client4xx,
            };
        }
        catch (OperationCanceledException)
        {
            outcome = Outcome.Timeout;
        }
        catch (HttpRequestException)
        {
            outcome = Outcome.TransportError;
        }

        var end = Stopwatch.GetTimestamp();
        var latencyUs = (end - intendedTicks) * 1_000_000 / Stopwatch.Frequency;
        var serviceUs = (end - sendTicks) * 1_000_000 / Stopwatch.Frequency;
        Interlocked.Decrement(ref _inflight);
        if (intendedTicks < _measureFromTicks)
        {
            Interlocked.Increment(ref Warmup.Outcomes[(int)outcome]);
            Warmup.ReadLatency.Record(latencyUs);
            return;
        }

        Interlocked.Increment(ref _r.Outcomes[(int)outcome]);
        lock (_r.StatusCodes) { _r.StatusCodes[status] = _r.StatusCodes.GetValueOrDefault(status) + 1; }
        var sec = Math.Min((int)((intendedTicks - _startTicks) / Stopwatch.Frequency), _r.Timeline.Length - 1);
        var s = _r.Timeline[Math.Max(0, sec)];
        var ok = outcome is Outcome.Ok3xx or Outcome.Ok2xx;
        if (isWrite)
        {
            Interlocked.Increment(ref _r.Writes);
            Interlocked.Increment(ref s.Writes);
            _r.WriteLatency.Record(latencyUs);
            ok = status == 201;
        }
        else
        {
            Interlocked.Increment(ref _r.Reads);
            Interlocked.Increment(ref s.Reads);
            _r.ReadLatency.Record(latencyUs);
            _r.ReadServiceTime.Record(serviceUs);
            s.Latency.Record(latencyUs);
            ok = status == 302;
        }

        if (ok) Interlocked.Increment(ref s.Ok);
        else if (status == 404) Interlocked.Increment(ref s.NotFound);
        else
        {
            Interlocked.Increment(ref s.Errors);
            if (outcome == Outcome.Timeout) Interlocked.Increment(ref s.Timeouts);
            if (status == 429) Interlocked.Increment(ref s.Status429);
            if (status >= 500) Interlocked.Increment(ref s.Status5xx);
        }
    }

    private double Elapsed() => (Stopwatch.GetTimestamp() - _startTicks) / (double)Stopwatch.Frequency;

    private static void UpdateMax(ref long target, long value)
    {
        long cur;
        while (value > (cur = Interlocked.Read(ref target)) && Interlocked.CompareExchange(ref target, value, cur) != cur) { }
    }
}
