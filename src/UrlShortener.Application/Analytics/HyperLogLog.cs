using System.Numerics;

namespace UrlShortener.Application.Analytics;

/// <summary>
/// HyperLogLog with p = 12 (4096 one-byte registers, ~1.6% standard error). One sketch per link per
/// UTC day; a date-range unique count merges the daily sketches (register-wise max), which is exact
/// for the union — unlike summing daily uniques. Input hashes are already uniform 64-bit HMACs.
/// </summary>
public sealed class HyperLogLog
{
    public const int Precision = 12;
    public const int RegisterCount = 1 << Precision;
    private static readonly double Alpha = 0.7213 / (1 + 1.079 / RegisterCount);
    private readonly byte[] _registers;

    public HyperLogLog() => _registers = new byte[RegisterCount];

    private HyperLogLog(byte[] registers) => _registers = registers;

    private const byte SparseTag = 0x53; // 'S'

    /// <summary>
    /// Reads either encoding: dense (exactly 4096 register bytes, the original format) or sparse
    /// ('S' followed by 3-byte (index hi, index lo, rank) entries). Unknown input yields an empty sketch.
    /// </summary>
    public static HyperLogLog FromBytes(byte[]? bytes)
    {
        if (bytes is { Length: RegisterCount })
        {
            return new HyperLogLog((byte[])bytes.Clone());
        }

        var h = new HyperLogLog();
        if (bytes is { Length: > 0 } && bytes[0] == SparseTag && (bytes.Length - 1) % 3 == 0)
        {
            for (var i = 1; i < bytes.Length; i += 3)
            {
                var index = (bytes[i] << 8) | bytes[i + 1];
                if (index < RegisterCount)
                {
                    h._registers[index] = Math.Max(h._registers[index], bytes[i + 2]);
                }
            }
        }

        return h;
    }

    /// <summary>
    /// Sparse encoding while it is smaller than the dense one (≤ 1364 non-zero registers, i.e. up to roughly a
    /// thousand distinct visitors): a link-day with 5 visitors stores 16 bytes instead of 4096. Most links are in
    /// the long tail, so this removes most of the sketch write volume (measured in docs/performance-report.md).
    /// </summary>
    public byte[] ToBytes()
    {
        var nonZero = 0;
        foreach (var r in _registers)
        {
            if (r != 0) nonZero++;
        }

        if (nonZero * 3 + 1 >= RegisterCount)
        {
            return (byte[])_registers.Clone();
        }

        var bytes = new byte[1 + nonZero * 3];
        bytes[0] = SparseTag;
        var o = 1;
        for (var i = 0; i < RegisterCount; i++)
        {
            if (_registers[i] == 0) continue;
            bytes[o++] = (byte)(i >> 8);
            bytes[o++] = (byte)i;
            bytes[o++] = _registers[i];
        }

        return bytes;
    }

    public void Add(ulong hash)
    {
        var index = (int)(hash >> (64 - Precision));
        var w = (hash << Precision) | (1UL << (Precision - 1));
        var rank = (byte)(BitOperations.LeadingZeroCount(w) + 1);
        if (rank > _registers[index])
        {
            _registers[index] = rank;
        }
    }

    public void Merge(HyperLogLog other)
    {
        for (var i = 0; i < RegisterCount; i++)
        {
            if (other._registers[i] > _registers[i])
            {
                _registers[i] = other._registers[i];
            }
        }
    }

    public long Estimate()
    {
        double sum = 0;
        var zeros = 0;
        foreach (var r in _registers)
        {
            sum += Math.Pow(2, -r);
            if (r == 0)
            {
                zeros++;
            }
        }

        var estimate = Alpha * RegisterCount * RegisterCount / sum;
        if (estimate <= 2.5 * RegisterCount && zeros > 0)
        {
            estimate = RegisterCount * Math.Log((double)RegisterCount / zeros); // linear counting for small sets
        }

        return (long)Math.Round(estimate);
    }
}
