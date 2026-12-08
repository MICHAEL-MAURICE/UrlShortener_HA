using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Npgsql;
using UrlShortener.Api.Host;
using UrlShortener.Application.Common;
using UrlShortener.Infrastructure;
using UrlShortener.ServiceDefaults;

if (ProbeCommand.TryRun(args, out var probeExit))
{
    return probeExit;
}

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("api");
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 16 * 1024);

builder.Services
    .AddCore(builder.Configuration)
    .AddMappingStore()
    .AddRegionalCache()
    .AddSql()
    .AddEdgePurging()
    .AddLinkUseCases();
builder.Services.AddSingleton<CallerResolver>();
builder.Services.AddHealthChecks()
    .AddCheck<DynamoHealthCheck>("dynamodb", tags: [ServiceDefaultsExtensions.ReadyTag])
    .AddCheck<PostgresHealthCheck>("postgres", tags: [ServiceDefaultsExtensions.ReadyTag])
    .AddCheck<RedisHealthCheck>("redis", tags: [ServiceDefaultsExtensions.ReadyTag]);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
});
builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = ctx =>
{
    var status = ctx.ProblemDetails.Status ?? ctx.HttpContext.Response.StatusCode;
    ctx.ProblemDetails.Extensions.TryAdd("code", ErrorResults.DefaultCode(status));
    ctx.ProblemDetails.Extensions.TryAdd("trace_id", System.Diagnostics.Activity.Current?.TraceId.ToString() ?? ctx.HttpContext.TraceIdentifier);
    ctx.ProblemDetails.Type ??= $"urn:urlshortener:error:{ctx.ProblemDetails.Extensions["code"]}";
});
builder.Services.AddOpenApi(o => o.AddDocumentTransformer<OpenApiDocumentTransformer>());

var app = builder.Build();
app.UseForwardedHeaders();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = ex => ex switch
    {
        DataStoreUnavailableException or IdAllocationUnavailableException or NpgsqlException => StatusCodes.Status503ServiceUnavailable,
        BadHttpRequestException bad => bad.StatusCode,
        _ => StatusCodes.Status500InternalServerError,
    },
});
app.UseStatusCodePages();
app.MapServiceDefaults();
app.MapOpenApi("/openapi/{documentName}.json");
app.MapApiEndpoints();
app.Run();
return 0;

