using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using UrlShortener.Application.Common;

namespace UrlShortener.ServiceDefaults;

public static class ServiceDefaultsExtensions
{
    public const string ReadyTag = "ready";

    /// <summary>
    /// Structured JSON logs, OpenTelemetry traces + metrics (OTLP when OTEL_EXPORTER_OTLP_ENDPOINT is set,
    /// Prometheus scrape endpoint always), health checks and trusted-proxy forwarded headers.
    /// </summary>
    public static WebApplicationBuilder AddServiceDefaults(this WebApplicationBuilder builder, string serviceName)
    {
        var config = builder.Configuration;
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(o =>
        {
            o.UseUtcTimestamp = true;
            o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
            o.IncludeScopes = false;
        });
        // Never let logging block request threads: during an error storm (thousands of stack traces per second) the
        // default console queue (2,500 entries, Wait mode) blocked thread-pool threads and turned a slow dependency
        // into thread-pool starvation (observed at 400 creates/s). Excess log lines are dropped instead.
        builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(o =>
        {
            o.QueueFullMode = Microsoft.Extensions.Logging.Console.ConsoleLoggerQueueFullMode.DropWrite;
            o.MaxQueueLength = 10_000;
        });

        var otlp = !string.IsNullOrWhiteSpace(config["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        var sampleRatio = config.GetValue("Telemetry:TraceSampleRatio", 1.0);
        var otel = builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r
                .AddService(serviceName, serviceInstanceId: Environment.MachineName)
                .AddAttributes([new("cloud.region", config["Region:Name"] ?? "local-1")]))
            .WithTracing(t => t
                .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(sampleRatio)))
                .AddSource(AppMetrics.ActivitySource.Name)
                // Default instrumentation records route/path and status only — not query strings,
                // request bodies or the Location header, so destination URLs stay out of traces.
                .AddAspNetCoreInstrumentation(o =>
                    o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/healthz") && !ctx.Request.Path.StartsWithSegments("/metrics"))
                .AddHttpClientInstrumentation())
            .WithMetrics(m => m
                .AddMeter(AppMetrics.MeterName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddPrometheusExporter());
        if (otlp)
        {
            otel.UseOtlpExporter();
            builder.Logging.AddOpenTelemetry(o =>
            {
                o.IncludeFormattedMessage = true;
                o.IncludeScopes = false;
            });
        }

        builder.Services.AddHealthChecks().AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);

        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            // Only addresses in Network:TrustedProxies may set X-Forwarded-For; everything else is ignored,
            // so a client cannot spoof its IP to dodge per-IP quotas.
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = config.GetValue("Network:ForwardLimit", 2);
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
            foreach (var cidr in config.GetSection("Network:TrustedProxies").Get<string[]>() ?? [])
            {
                if (System.Net.IPNetwork.TryParse(cidr, out var net))
                {
                    o.KnownIPNetworks.Add(net);
                }
                else if (IPAddress.TryParse(cidr, out var ip))
                {
                    o.KnownProxies.Add(ip);
                }
            }
        });

        return builder;
    }

    public static WebApplication MapServiceDefaults(this WebApplication app)
    {
        app.MapHealthChecks("/healthz/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") });
        app.MapHealthChecks("/healthz/ready", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(ReadyTag),
            ResponseWriter = WriteHealthJson,
        });
        app.MapPrometheusScrapingEndpoint("/metrics");
        return app;
    }

    private static Task WriteHealthJson(HttpContext ctx, HealthReport report)
    {
        ctx.Response.ContentType = "application/json";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.ToDictionary(e => e.Key, e => new { status = e.Value.Status.ToString(), e.Value.Description }),
        }));
    }
}
