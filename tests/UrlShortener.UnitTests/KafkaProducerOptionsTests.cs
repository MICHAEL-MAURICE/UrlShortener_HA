using UrlShortener.Infrastructure.Kafka;
using Xunit;

namespace UrlShortener.UnitTests;

/// <summary>
/// Chaos experiment kafka-down (docs/performance-report.md §11.5): a 30 s message timeout lost every click of a broker
/// outage longer than ~30 s. The producer now keeps clicks for 5 minutes, bounded by message count and memory.
/// </summary>
public sealed class KafkaProducerOptionsTests
{
    [Fact]
    public void Defaults_ride_out_a_multi_minute_broker_outage_with_bounded_memory()
    {
        var o = new KafkaOptions();

        Assert.Equal(300_000, o.MessageTimeoutMs);
        Assert.Equal(200_000, o.QueueBufferingMaxMessages);
        Assert.Equal(65_536, o.QueueBufferingMaxKbytes);
    }
}
