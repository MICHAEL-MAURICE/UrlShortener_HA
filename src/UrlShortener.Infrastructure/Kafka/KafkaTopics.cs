using Confluent.Kafka;
using Confluent.Kafka.Admin;

namespace UrlShortener.Infrastructure.Kafka;

public static class KafkaTopics
{
    /// <summary>Idempotent topic creation (local/dev; production topics are created by Terraform).</summary>
    public static async Task EnsureAsync(KafkaOptions o, CancellationToken ct)
    {
        using var admin = new AdminClientBuilder(o.Secure(new AdminClientConfig { BootstrapServers = o.BootstrapServers })).Build();
        try
        {
            await admin.CreateTopicsAsync([new TopicSpecification
            {
                Name = o.ClickTopic,
                NumPartitions = o.ClickTopicPartitions,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string> { ["retention.ms"] = (7L * 24 * 3600 * 1000).ToString() },
            }]).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code is ErrorCode.TopicAlreadyExists or ErrorCode.NoError))
        {
        }
    }
}
