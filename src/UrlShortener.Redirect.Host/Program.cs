using UrlShortener.Infrastructure;
using UrlShortener.Redirect.Host;
using UrlShortener.ServiceDefaults;

if (ProbeCommand.TryRun(args, out var probeExit))
{
    return probeExit;
}

var builder = WebApplication.CreateSlimBuilder(args);
builder.AddServiceDefaults("redirect");
builder.Services
    .AddCore(builder.Configuration)
    .AddMappingStore()
    .AddRegionalCache()
    .AddRedirectPath();
builder.Services.AddSingleton<EdgeTrust>();
builder.Services.AddSingleton<ClickCapture>();
builder.Services.AddHealthChecks()
    .AddCheck<DynamoHealthCheck>("dynamodb", tags: [ServiceDefaultsExtensions.ReadyTag])
    .AddCheck<RedisHealthCheck>("redis", tags: [ServiceDefaultsExtensions.ReadyTag]);

var app = builder.Build();
app.UseForwardedHeaders();
app.MapServiceDefaults();
app.MapRedirects();
app.Run();
return 0;

