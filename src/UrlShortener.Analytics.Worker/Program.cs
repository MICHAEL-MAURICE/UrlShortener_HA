using UrlShortener.Analytics.Worker;
using UrlShortener.Infrastructure;
using UrlShortener.ServiceDefaults;

if (ProbeCommand.TryRun(args, out var probeExit))
{
    return probeExit;
}

// A web host only to expose /healthz and /metrics; all real work happens in hosted services.
var builder = WebApplication.CreateSlimBuilder(args);
builder.AddServiceDefaults("analytics-worker");
builder.Services
    .AddCore(builder.Configuration)
    .AddMappingStore()
    .AddRegionalCache()
    .AddSql()
    .AddEdgePurging()
    .AddLinkUseCases()
    .AddAnalyticsProcessing()
    .AddStreamInvalidation();
builder.Services.Configure<MaintenanceOptions>(builder.Configuration.GetSection(MaintenanceOptions.Section));
builder.Services.AddHostedService<MaintenanceService>();
builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres", tags: [ServiceDefaultsExtensions.ReadyTag])
    .AddCheck<KafkaConsumerHealthCheck>("consumer", tags: [ServiceDefaultsExtensions.ReadyTag]);

var app = builder.Build();
app.MapServiceDefaults();
app.Run();
return 0;

