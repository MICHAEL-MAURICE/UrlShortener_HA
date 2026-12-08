using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using UrlShortener.Application.Common;
using UrlShortener.Infrastructure;
using UrlShortener.Infrastructure.DynamoDb;
using UrlShortener.Infrastructure.Kafka;
using UrlShortener.Infrastructure.Postgres;

// Repeatable initialization (safe to run any number of times):
//   init               create DynamoDB table + lease, run SQL migrations, seed reference/demo data, create topics
//   move-lease <region>  failover drill: move the write lease to <region> and bump the epoch
var builder = Host.CreateApplicationBuilder(args.Where(a => !a.StartsWith("move-lease", StringComparison.Ordinal) && a != "init").ToArray());
var config = builder.Configuration;
using var loggerFactory = LoggerFactory.Create(l => l.AddSimpleConsole(o => o.SingleLine = true));
var log = loggerFactory.CreateLogger("init");
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var ct = cts.Token;

var dynamoOptions = config.GetSection(DynamoOptions.Section).Get<DynamoOptions>() ?? new DynamoOptions();
var regionOptions = config.GetSection(RegionOptions.Section).Get<RegionOptions>() ?? new RegionOptions();
var pgOptions = config.GetSection(PostgresOptions.Section).Get<PostgresOptions>() ?? new PostgresOptions();
var idOptions = config.GetSection(IdAllocationOptions.Section).Get<IdAllocationOptions>() ?? new IdAllocationOptions();
var kafkaOptions = config.GetSection(KafkaOptions.Section).Get<KafkaOptions>() ?? new KafkaOptions();
var abuseOptions = config.GetSection(AbuseOptions.Section).Get<AbuseOptions>() ?? new AbuseOptions();
dynamoOptions.TimeoutMs = 5000;
dynamoOptions.MaxRetries = 3;
using var dynamo = DependencyInjection.CreateDynamoClient(dynamoOptions);

if (args.Length >= 2 && args[0] == "move-lease")
{
    await DynamoSchema.MoveLeaseAsync(dynamo, dynamoOptions.TableName, args[1], DateTimeOffset.UtcNow, ct);
    log.LogInformation("Write lease moved to {Region}", args[1]);
    return 0;
}

await Retry("DynamoDB table + lease", async () =>
{
    await DynamoSchema.EnsureTableAsync(dynamo, dynamoOptions.TableName, ct);
    var seeded = await DynamoSchema.SeedLeaseAsync(dynamo, dynamoOptions.TableName, regionOptions.Name, ct);
    log.LogInformation("Table {Table} ready; lease {State}", dynamoOptions.TableName, seeded ? $"seeded for {regionOptions.Name}" : "already present (left unchanged)");
});

await using var ds = NpgsqlDataSource.Create(pgOptions.ConnectionString);
await Retry("PostgreSQL migrations + seed", async () =>
{
    var applied = await MigrationRunner.RunAsync(ds, ct);
    log.LogInformation("Migrations applied: {Applied}", applied.Count == 0 ? "none (up to date)" : string.Join(", ", applied));
    await DemoSeeder.SeedReferenceDataAsync(ds, idOptions.RegionSlot, regionOptions.Name, abuseOptions.BlockedDomains, ct);
    if (config.GetValue("Init:SeedDemoUsers", false))
    {
        await DemoSeeder.SeedDemoUsersAsync(ds, ct);
        log.LogInformation("Demo users seeded: {Users}", string.Join(", ", DemoSeeder.DemoUsers.Select(u => u.Id)));
    }
});

await Retry("Kafka topics", async () =>
{
    await KafkaTopics.EnsureAsync(kafkaOptions, ct);
    log.LogInformation("Topic {Topic} ready ({Partitions} partitions)", kafkaOptions.ClickTopic, kafkaOptions.ClickTopicPartitions);
});

log.LogInformation("Initialization complete");
return 0;

async Task Retry(string step, Func<Task> action)
{
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await action();
            return;
        }
        catch (Exception ex) when (attempt < 30 && !ct.IsCancellationRequested)
        {
            log.LogWarning("{Step} not ready (attempt {Attempt}): {Error}", step, attempt, ex.Message);
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }
}
