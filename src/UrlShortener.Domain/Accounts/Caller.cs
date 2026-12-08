namespace UrlShortener.Domain.Accounts;

public enum PlanTier
{
    Anonymous = 0,
    Registered = 1,
    Premium = 2,
}

/// <summary>Who is making a request. ClientIp is the trusted-proxy-resolved client address.</summary>
public sealed record Caller(string? UserId, PlanTier Plan, bool IsAdmin, string ClientIp, int? QuotaOverridePerHour = null)
{
    public bool IsAuthenticated => UserId is not null;

    public static Caller Anonymous(string clientIp) => new(null, PlanTier.Anonymous, false, clientIp);
}
