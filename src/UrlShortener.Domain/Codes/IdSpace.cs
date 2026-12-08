namespace UrlShortener.Domain.Codes;

/// <summary>
/// The generated-code ID budget. Generated codes are exactly <see cref="CodeLength"/> Base62
/// characters, so the usable ID space is 62^7 = 3,521,614,606,208 (~2^41.68).
/// The space is split into <see cref="RegionSlots"/> disjoint slots so each write region
/// allocates from its own range; two regions can never mint the same ID, even during a
/// split-brain failover.
/// </summary>
public static class IdSpace
{
    public const int CodeLength = 7;
    public const ulong Capacity = 3_521_614_606_208UL; // 62^7
    public const int RegionSlots = 8;
    public const ulong SlotSize = Capacity / RegionSlots; // 440,201,825,776

    public static ulong SlotStart(int slot) => (ulong)slot * SlotSize;

    public static ulong SlotEnd(int slot) => SlotStart(slot) + SlotSize; // exclusive

    public static bool IsInSpace(ulong id) => id < Capacity;
}
