using Amazon;
using Amazon.CloudFront;
using Amazon.DynamoDBv2;
using Amazon.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using StackExchange.Redis;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Abuse;
using UrlShortener.Application.Analytics;
using UrlShortener.Application.Common;
using UrlShortener.Application.Links;
using UrlShortener.Application.Redirects;
using UrlShortener.Domain.Codes;
using UrlShortener.Infrastructure.DynamoDb;
using UrlShortener.Infrastructure.Edge;
using UrlShortener.Infrastructure.Geo;
using UrlShortener.Infrastructure.Kafka;
using UrlShortener.Infrastructure.Postgres;
using UrlShortener.Infrastructure.Redis;

namespace UrlShortener.Infrastructure;

/// <summary>Composition building blocks. Each host registers only the slices it needs.</summary>
public static class DependencyInjection
{
    public static IServiceCollection AddCore(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<LinkOptions>(config.GetSection(LinkOptions.Section));
        services.Configure<CacheOptions>(config.GetSection(CacheOptions.Section));
        services.Configure<QuotaOptions>(config.GetSection(QuotaOptions.Section));
        services.Configure<AnalyticsOptions>(config.GetSection(AnalyticsOptions.Section));
        services.Configure<RegionOptions>(config.GetSection(RegionOptions.Section));
        services.Configure<DynamoOptions>(config.GetSection(DynamoOptions.Section));
        services.Configure<RedisOptions>(config.GetSection(RedisOptions.Section));
        services.Configure<PostgresOptions>(config.GetSection(PostgresOptions.Section));
        services.Configure<IdAllocationOptions>(config.GetSection(IdAllocationOptions.Section));
        services.Configure<KafkaOptions>(config.GetSection(KafkaOptions.Section));
        services.Configure<EdgeOptions>(config.GetSection(EdgeOptions.Section));
        services.Configure<AbuseOptions>(config.GetSection(AbuseOptions.Section));
        services.Configure<GeoOptions>(config.GetSection(GeoOptions.Section));
        services.Configure<ArcOptions>(config.GetSection(ArcOptions.Section));
        services.Configure<StreamInvalidatorOptions>(config.GetSection(StreamInvalidatorOptions.Section));
        services.AddSingleton(TimeProvider.System);
        services.AddMetrics();
        services.AddSingleton<AppMetrics>();
        services.AddSingleton<CacheTtlPolicy>();
        return services;
    }

    public static IServiceCollection AddMappingStore(this IServiceCollection services)
    {
        services.AddSingleton<IAmazonDynamoDB>(sp => CreateDynamoClient(sp.GetRequiredService<IOptions<DynamoOptions>>().Value));
        services.AddSingleton<ILinkStore, DynamoLinkStore>();
        services.Configure<ArcOptions>(o => { });
        services.AddSingleton<DynamoWriteLease>();
        services.AddSingleton<ArcWriteLease>();
        // Region:LeaseProvider = DynamoItem (local/dev emulation) | Route53Arc (production)
        services.AddSingleton<IWriteLease>(sp =>
            string.Equals(sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Region:LeaseProvider"], "Route53Arc", StringComparison.OrdinalIgnoreCase)
                ? sp.GetRequiredService<ArcWriteLease>()
                : sp.GetRequiredService<DynamoWriteLease>());
        return services;
    }

    public static IAmazonDynamoDB CreateDynamoClient(DynamoOptions o)
    {
        var config = new AmazonDynamoDBConfig
        {
            Timeout = TimeSpan.FromMilliseconds(o.TimeoutMs),
            MaxErrorRetry = o.MaxRetries,
            RetryMode = RequestRetryMode.Standard,
        };
        if (!string.IsNullOrEmpty(o.ServiceUrl))
        {
            config.ServiceURL = o.ServiceUrl;
            config.AuthenticationRegion = o.AwsRegion;
            return new AmazonDynamoDBClient(new BasicAWSCredentials(o.LocalAccessKey ?? "local", o.LocalSecretKey ?? "local"), config);
        }

        config.RegionEndpoint = RegionEndpoint.GetBySystemName(o.AwsRegion);
        return new AmazonDynamoDBClient(config); // default credential chain (ECS task role)
    }

    public static IServiceCollection AddRegionalCache(this IServiceCollection services)
    {
        services.AddSingleton<IConnectionMultiplexer>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<RedisOptions>>().Value;
            var cfg = ConfigurationOptions.Parse(o.ConnectionString);
            cfg.AbortOnConnectFail = false; // start (and serve from DynamoDB) even when Redis is down
            cfg.ConnectTimeout = 2000;
            cfg.ConnectRetry = 1;
            cfg.ReconnectRetryPolicy = new ExponentialRetry(500, 5000);
            return ConnectionMultiplexer.Connect(cfg);
        });
        services.AddSingleton<RedisResilience>();
        services.AddSingleton<ILinkCache, RedisLinkCache>();
        services.AddSingleton<IInvalidationPublisher, RedisInvalidationPublisher>();
        services.AddSingleton<IRateLimiter, RedisRateLimiter>();
        return services;
    }

    /// <summary>Redirect host read path: L1 + coalescing + resolver + invalidation subscriber + click publishing.</summary>
    public static IServiceCollection AddRedirectPath(this IServiceCollection services)
    {
        services.AddSingleton<HotKeyCache>();
        services.AddSingleton<LinkResolver>();
        services.AddHostedService<RedisInvalidationSubscriber>();
        services.AddClickPublishing();
        return services;
    }

    public static IServiceCollection AddClickPublishing(this IServiceCollection services)
    {
        services.AddSingleton<ClickEventFactory>();
        services.AddSingleton<KafkaClickPublisher>();
        services.AddSingleton<IClickPublisher>(sp => sp.GetRequiredService<KafkaClickPublisher>());
        services.AddHostedService(sp => sp.GetRequiredService<KafkaClickPublisher>());
        return services;
    }

    public static IServiceCollection AddSql(this IServiceCollection services)
    {
        services.AddSingleton(sp => new NpgsqlDataSourceBuilder(sp.GetRequiredService<IOptions<PostgresOptions>>().Value.ConnectionString).Build());
        services.AddMemoryCache();
        services.AddSingleton<ILinkIndex, PgLinkIndex>();
        services.AddSingleton<ILinkArchive, PgLinkArchive>();
        services.AddSingleton<IAbuseReportStore, PgAbuseReportStore>();
        services.AddSingleton<IBlockedDomainProvider, PgBlockedDomainProvider>();
        services.AddSingleton<PgAccountDirectory>();
        services.AddSingleton<IStatsReader, PgStatsReader>();
        services.AddSingleton<IIdAllocator, PgIdAllocator>();
        return services;
    }

    public static IServiceCollection AddEdgePurging(this IServiceCollection services)
    {
        services.AddHttpClient<EmulatorEdgePurgeBackend>(c => c.Timeout = TimeSpan.FromSeconds(5));
        services.AddSingleton<IEdgePurgeBackend>(sp => sp.GetRequiredService<IOptions<EdgeOptions>>().Value.Mode switch
        {
            EdgeMode.Emulator => sp.GetRequiredService<EmulatorEdgePurgeBackend>(),
            EdgeMode.CloudFront => new CloudFrontEdgePurgeBackend(new AmazonCloudFrontClient(), sp.GetRequiredService<IOptions<EdgeOptions>>()),
            _ => new NoopEdgePurgeBackend(),
        });
        services.AddSingleton<EdgePurgeQueue>();
        services.AddSingleton<IEdgeCachePurger>(sp => sp.GetRequiredService<EdgePurgeQueue>());
        services.AddHostedService(sp => sp.GetRequiredService<EdgePurgeQueue>());
        return services;
    }

    /// <summary>Control-plane use cases (API host and the worker's archival job).</summary>
    public static IServiceCollection AddLinkUseCases(this IServiceCollection services)
    {
        services.AddSingleton(sp => new CodePermutation(sp.GetRequiredService<IOptions<IdAllocationOptions>>().Value.PermutationKey));
        services.AddSingleton<DestinationPolicy>();
        services.AddSingleton<CreateLinkHandler>();
        services.AddSingleton<LinkLifecycleService>();
        services.AddSingleton<AbuseReportHandler>();
        services.AddSingleton<StatsQueryHandler>();
        return services;
    }

    /// <summary>Regional cache invalidation from the local DynamoDB Streams replica (StreamInvalidator:Enabled).</summary>
    public static IServiceCollection AddStreamInvalidation(this IServiceCollection services)
    {
        services.AddHostedService<StreamInvalidator>();
        return services;
    }

    public static IServiceCollection AddAnalyticsProcessing(this IServiceCollection services)
    {
        services.AddSingleton<ICountryResolver, CidrCountryResolver>();
        services.AddSingleton<ClickEnricher>();
        services.AddSingleton<IClickSink, PgClickSink>();
        services.AddSingleton<ClickProcessor>();
        services.AddSingleton<PgAnalyticsMaintenance>();
        services.AddSingleton<KafkaClickConsumer>();
        services.AddHostedService(sp => sp.GetRequiredService<KafkaClickConsumer>());
        return services;
    }
}
