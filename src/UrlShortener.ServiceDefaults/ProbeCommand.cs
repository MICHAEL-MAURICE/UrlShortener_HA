namespace UrlShortener.ServiceDefaults;

/// <summary>
/// `dotnet App.dll --probe [path]` performs an HTTP GET against this container's own health
/// endpoint and exits 0/1. Used by Docker HEALTHCHECK on distroless (chiseled) images, which have
/// no shell, curl or wget.
/// </summary>
public static class ProbeCommand
{
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        var index = Array.IndexOf(args, "--probe");
        if (index < 0)
        {
            return false;
        }

        var path = args.Length > index + 1 ? args[index + 1] : "/healthz/ready";
        var port = (Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS") ?? "8080").Split(';', ',')[0];
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var response = http.GetAsync($"http://127.0.0.1:{port}{path}").GetAwaiter().GetResult();
            exitCode = response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception)
        {
            exitCode = 1;
        }

        return true;
    }
}
