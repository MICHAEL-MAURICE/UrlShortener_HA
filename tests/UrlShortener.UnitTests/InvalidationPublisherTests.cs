using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Options;
using Polly.Timeout;
using StackExchange.Redis;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Redirects;
using UrlShortener.Infrastructure.Redis;
using Xunit;

namespace UrlShortener.UnitTests;

/// <summary>
/// Regression for chaos experiment redis-partition: an unreachable Redis must not hold a create for the multiplexer's
/// own 5 s async timeout. The publish has to fail fast through the resilience pipeline (50 ms timeout).
/// </summary>
public sealed class InvalidationPublisherTests
{
    [Fact]
    public async Task Publish_to_unresponsive_redis_times_out_within_the_pipeline_timeout()
    {
        var options = Options.Create(new RedisOptions { OperationTimeoutMs = 50 });
        var hanging = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new RedisInvalidationPublisher(StubMultiplexer.Create(hanging.Task), options, new RedisResilience(options));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutRejectedException>(() => publisher.PublishAsync(new LinkInvalidation("abc1234", 2, CachedState.Inactive)));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"publish took {sw.Elapsed}");
    }

    [Fact]
    public async Task Publish_to_healthy_redis_completes()
    {
        var options = Options.Create(new RedisOptions());
        var publisher = new RedisInvalidationPublisher(StubMultiplexer.Create(Task.FromResult(1L)), options, new RedisResilience(options));

        await publisher.PublishAsync(new LinkInvalidation("abc1234", 2, CachedState.Active));
    }

    /// <summary>Interface stubs without a mocking library: only GetSubscriber / PublishAsync are implemented.</summary>
    public class StubMultiplexer : DispatchProxy
    {
        private ISubscriber? _subscriber;

        public static IConnectionMultiplexer Create(Task<long> publishResult)
        {
            var sub = DispatchProxy.Create<ISubscriber, StubSubscriber>();
            ((StubSubscriber)(object)sub).Result = publishResult;
            var mux = DispatchProxy.Create<IConnectionMultiplexer, StubMultiplexer>();
            ((StubMultiplexer)(object)mux)._subscriber = sub;
            return mux;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IConnectionMultiplexer.GetSubscriber)
                ? _subscriber
                : throw new NotSupportedException(targetMethod?.Name);
    }

    public class StubSubscriber : DispatchProxy
    {
        public Task<long> Result { get; set; } = Task.FromResult(0L);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(ISubscriber.PublishAsync)
                ? Result
                : throw new NotSupportedException(targetMethod?.Name);
    }
}
