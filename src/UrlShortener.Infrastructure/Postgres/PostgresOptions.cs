namespace UrlShortener.Infrastructure.Postgres;

public sealed class PostgresOptions
{
    public const string Section = "Postgres";

    public string ConnectionString { get; set; } = "Host=localhost;Database=urlshortener;Username=app;Password=app";
}

public sealed class IdAllocationOptions
{
    public const string Section = "IdAllocation";

    /// <summary>Region slot (0..7). Each write region owns exactly one slot.</summary>
    public int RegionSlot { get; set; }

    /// <summary>IDs leased per round trip. Unused IDs in a block are lost on restart (by design).</summary>
    public int BlockSize { get; set; } = 1000;

    /// <summary>Prefetch the next block when this fraction of the current block remains.</summary>
    public double PrefetchRatio { get; set; } = 0.2;

    /// <summary>Safety gap applied once per new write-lease epoch (covers increments lost in an async-replica failover).</summary>
    public long FailoverGap { get; set; } = 100_000_000;

    /// <summary>Feistel key for the ID→code permutation. Part of the namespace: never change after launch.</summary>
    public ulong PermutationKey { get; set; } = 0x5EED_1234_ABCD_0001;
}
