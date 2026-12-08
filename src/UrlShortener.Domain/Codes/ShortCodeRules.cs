namespace UrlShortener.Domain.Codes;

/// <summary>
/// Rules shared by generated codes and custom aliases. Both live in ONE case-sensitive namespace:
/// the mapping store's primary key. Case is preserved end to end (routing, edge cache key,
/// Redis key, DynamoDB key) — "AbC1234" and "abc1234" are different links.
/// Reserved words are compared case-insensitively so "API", "Api" and "api" are all rejected.
/// </summary>
public static class ShortCodeRules
{
    public const int AliasMinLength = 4;
    public const int AliasMaxLength = 32;
    public const int MaxPathCodeLength = AliasMaxLength;

    /// <summary>Path segments that are routes, operational endpoints or brand-sensitive words.</summary>
    public static readonly IReadOnlySet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "api", "admin", "healthz", "livez", "readyz", "health", "metrics", "openapi", "swagger", "docs",
        "static", "assets", "login", "logout", "signin", "signup", "register", "account", "settings",
        "stats", "edge", "_edge", "robots", "favicon", "status", "help", "about", "terms", "privacy",
        "abuse", "report", "www", "app", "links", "shorten", "dashboard", "support", "security",
    };

    /// <summary>
    /// Cheap syntactic check used on the redirect hot path before touching any cache or store.
    /// Anything that could never have been issued is an authoritative 404 with zero I/O.
    /// </summary>
    public static bool IsValidPathCode(ReadOnlySpan<char> code)
    {
        if (code.Length is 0 or > MaxPathCodeLength)
        {
            return false;
        }

        foreach (var c in code)
        {
            if (!IsAliasChar(c))
            {
                return false;
            }
        }

        return true;
    }

    public static AliasValidation ValidateAlias(string? alias)
    {
        if (string.IsNullOrEmpty(alias))
        {
            return AliasValidation.Invalid("custom_alias must not be empty.");
        }

        if (alias.Length is < AliasMinLength or > AliasMaxLength)
        {
            return AliasValidation.Invalid($"custom_alias must be {AliasMinLength}-{AliasMaxLength} characters.");
        }

        foreach (var c in alias)
        {
            if (!IsAliasChar(c))
            {
                return AliasValidation.Invalid("custom_alias may contain only A-Z, a-z, 0-9, '-' and '_'.");
            }
        }

        if (!Base62.IsBase62(alias[0]) || !Base62.IsBase62(alias[^1]))
        {
            return AliasValidation.Invalid("custom_alias must start and end with a letter or digit.");
        }

        if (IsReserved(alias))
        {
            return AliasValidation.Invalid("custom_alias is a reserved word.");
        }

        return AliasValidation.Ok;
    }

    public static bool IsReserved(string code) => Reserved.Contains(code);

    private static bool IsAliasChar(char c) => Base62.IsBase62(c) || c is '-' or '_';
}

public readonly record struct AliasValidation(bool IsValid, string? Error)
{
    public static AliasValidation Ok => new(true, null);

    public static AliasValidation Invalid(string error) => new(false, error);
}
