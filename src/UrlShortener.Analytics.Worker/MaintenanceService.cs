using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Application.Links;
using UrlShortener.Infrastructure.Postgres;

namespace UrlShortener.Analytics.Worker;

public sealed class MaintenanceOptions
{
    public const string Section = "Maintenance";

    public bool Enabled { get; set; } = true;
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Inactive (disabled/deleted) or expired mappings older than this are archived to cold storage.</summary>
    public TimeSpan ArchiveAfter { get; set; } = TimeSpan.FromDays(365);

    public int ArchiveBatchSize { get; set; } = 500;
}

/// <summary>
/// Periodic jobs: (1) raw-click retention (delete rows older than Analytics:RawRetention; aggregates are
/// kept), (2) archival of old inactive mappings (long_url moved to cold storage, tombstone keeps the code).
/// Archival only runs in the region holding the write lease (LinkLifecycleService checks it).
/// </summary>
public sealed class MaintenanceService(
    IServiceProvider services,
    IOptions<MaintenanceOptions> options,
    IOptions<AnalyticsOptions> analytics,
    TimeProvider time,
    ILogger<MaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        using var timer = new PeriodicTimer(options.Value.Interval);
        do
        {
            await RunOnceAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        try
        {
            var purged = await services.GetRequiredService<PgAnalyticsMaintenance>()
                .PurgeRawAsync(now - analytics.Value.RawRetention, 5000, ct);
            logger.LogInformation("Raw click retention: purged {Count} rows older than {Days} days", purged, analytics.Value.RawRetention.TotalDays);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Raw click retention failed");
        }

        try
        {
            var index = services.GetRequiredService<ILinkIndex>();
            var lifecycle = services.GetRequiredService<LinkLifecycleService>();
            var candidates = await index.FindArchiveCandidatesAsync(now - options.Value.ArchiveAfter, options.Value.ArchiveBatchSize, ct);
            var archived = 0;
            foreach (var code in candidates)
            {
                if (await lifecycle.ArchiveAsync(code, ct))
                {
                    archived++;
                }
            }

            if (candidates.Count > 0)
            {
                logger.LogInformation("Archival: {Archived}/{Candidates} mappings archived", archived, candidates.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Archival run failed");
        }
    }
}
