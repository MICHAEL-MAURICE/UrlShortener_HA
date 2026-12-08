using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace UrlShortener.Api.Host;

/// <summary>Adds API metadata and the bearer API-key scheme to the generated OpenAPI document.</summary>
internal sealed class OpenApiDocumentTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        document.Info = new OpenApiInfo
        {
            Title = "URL Shortener API",
            Version = "v1",
            Description = "Create and manage short links and read click analytics. Redirects are served by the redirect host at GET /{shortCode}. " +
                          "Authentication: optional API key as 'Authorization: Bearer <key>'. Errors use RFC 9457 problem details with a stable 'code'.",
        };
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["ApiKey"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            Description = "API key issued per account. Omit for anonymous creation.",
        };
        return Task.CompletedTask;
    }
}
