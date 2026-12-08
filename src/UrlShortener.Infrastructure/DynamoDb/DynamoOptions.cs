namespace UrlShortener.Infrastructure.DynamoDb;

public sealed class DynamoOptions
{
    public const string Section = "DynamoDb";

    /// <summary>Set for DynamoDB Local (http://dynamodb:8000). Leave empty in AWS to use the regional endpoint.</summary>
    public string? ServiceUrl { get; set; }

    public string AwsRegion { get; set; } = "us-east-1";
    public string TableName { get; set; } = "url_mappings";

    /// <summary>Per-attempt HTTP timeout. Redirect p95 budget is 100 ms end to end.</summary>
    public int TimeoutMs { get; set; } = 150;

    /// <summary>SDK retries (Standard retry mode also enforces a client-side retry token bucket — the retry budget).</summary>
    public int MaxRetries { get; set; } = 1;

    /// <summary>Static credentials for DynamoDB Local only; AWS uses the task role.</summary>
    public string? LocalAccessKey { get; set; }
    public string? LocalSecretKey { get; set; }
}
