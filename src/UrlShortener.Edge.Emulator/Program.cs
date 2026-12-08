using System.Net;
using UrlShortener.Edge.Emulator;
using UrlShortener.Infrastructure;

if (args.Contains("--probe"))
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        return (await http.GetAsync("http://127.0.0.1:8080/_edge/health")).IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception)
    {
        return 1;
    }
}

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o => o.UseUtcTimestamp = true);
builder.Services.Configure<EdgeEmulatorOptions>(builder.Configuration.GetSection(EdgeEmulatorOptions.Section));
builder.Services.AddCore(builder.Configuration).AddClickPublishing();
builder.Services.AddSingleton<EdgeCache>();
builder.Services.AddHttpClient("origin", c => c.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromSeconds(5), // re-resolve DNS so replicas share load
        MaxConnectionsPerServer = 512,
    });

var app = builder.Build();
app.MapEdge();
app.Run();
return 0;
