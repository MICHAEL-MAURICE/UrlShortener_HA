using System.Collections.Concurrent;

namespace UrlShortener.Application.Redirects;

/// <summary>
/// Single-flight per key: concurrent misses for the same code share one cache/store round trip
/// per instance. This is what keeps a cold viral key from stampeding Redis or DynamoDB.
/// </summary>
public sealed class RequestCoalescer<T>
{
    private readonly ConcurrentDictionary<string, Lazy<Task<T>>> _inflight = new(StringComparer.Ordinal);

    public int InFlight => _inflight.Count;

    public Task<T> RunAsync(string key, Func<Task<T>> factory, out bool joined)
    {
        var mine = new Lazy<Task<T>>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        var winner = _inflight.GetOrAdd(key, mine);
        joined = !ReferenceEquals(winner, mine);
        if (joined)
        {
            return winner.Value;
        }

        var task = winner.Value;
        task.ContinueWith(_ => _inflight.TryRemove(KeyValuePair.Create(key, winner)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }
}
