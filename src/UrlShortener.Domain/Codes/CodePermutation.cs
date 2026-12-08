namespace UrlShortener.Domain.Codes;

/// <summary>
/// Keyed bijection over [0, 62^7) so sequential IDs do not produce sequential, enumerable codes.
/// Implementation: a 6-round balanced Feistel network on 42 bits with cycle-walking back into
/// the 62^7 domain (2^42 / 62^7 ≈ 1.25, so on average 1.25 Feistel evaluations per ID).
/// This is obfuscation, not encryption: it stops trivial enumeration but is not a security boundary.
/// The key is part of the namespace definition and must never change once codes have been issued
/// (a change would not corrupt data — the conditional insert still guarantees uniqueness — but it
/// would cause collisions with previously issued codes and burn retries).
/// </summary>
public sealed class CodePermutation
{
    private const int HalfBits = 21;
    private const ulong HalfMask = (1UL << HalfBits) - 1;
    private const int Rounds = 6;
    private readonly ulong[] _roundKeys = new ulong[Rounds];

    public CodePermutation(ulong key)
    {
        var state = key;
        for (var i = 0; i < Rounds; i++)
        {
            _roundKeys[i] = SplitMix64(ref state);
        }
    }

    public ulong Permute(ulong id)
    {
        if (!IdSpace.IsInSpace(id))
        {
            throw new ArgumentOutOfRangeException(nameof(id), "ID is outside the 7-character code space.");
        }

        var x = id;
        do
        {
            x = Forward(x);
        } while (x >= IdSpace.Capacity);

        return x;
    }

    public ulong Unpermute(ulong code)
    {
        if (!IdSpace.IsInSpace(code))
        {
            throw new ArgumentOutOfRangeException(nameof(code));
        }

        var x = code;
        do
        {
            x = Backward(x);
        } while (x >= IdSpace.Capacity);

        return x;
    }

    public string ToCode(ulong id) => Base62.Encode(Permute(id), IdSpace.CodeLength);

    private ulong Forward(ulong x)
    {
        var left = (x >> HalfBits) & HalfMask;
        var right = x & HalfMask;
        for (var i = 0; i < Rounds; i++)
        {
            var next = left ^ Round(right, _roundKeys[i]);
            left = right;
            right = next;
        }

        return (left << HalfBits) | right;
    }

    private ulong Backward(ulong x)
    {
        var left = (x >> HalfBits) & HalfMask;
        var right = x & HalfMask;
        for (var i = Rounds - 1; i >= 0; i--)
        {
            var prev = right ^ Round(left, _roundKeys[i]);
            right = left;
            left = prev;
        }

        return (left << HalfBits) | right;
    }

    private static ulong Round(ulong half, ulong key)
    {
        var z = half ^ key;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return z & HalfMask;
    }

    private static ulong SplitMix64(ref ulong state)
    {
        var z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
