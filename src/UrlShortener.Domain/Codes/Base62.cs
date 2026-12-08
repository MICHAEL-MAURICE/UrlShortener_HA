namespace UrlShortener.Domain.Codes;

/// <summary>
/// Base62 codec using the alphabet 0-9, A-Z, a-z. Codes are case-sensitive:
/// "abc1234" and "ABC1234" are different codes.
/// </summary>
public static class Base62
{
    public const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    private static readonly sbyte[] Lookup = BuildLookup();

    public static string Encode(ulong value, int minLength = 1)
    {
        Span<char> buffer = stackalloc char[11]; // ulong.MaxValue needs 11 Base62 digits
        var pos = buffer.Length;
        do
        {
            buffer[--pos] = Alphabet[(int)(value % 62)];
            value /= 62;
        } while (value > 0);

        while (buffer.Length - pos < minLength)
        {
            buffer[--pos] = '0';
        }

        return new string(buffer[pos..]);
    }

    public static bool TryDecode(ReadOnlySpan<char> text, out ulong value)
    {
        value = 0;
        if (text.IsEmpty || text.Length > 11)
        {
            return false;
        }

        foreach (var c in text)
        {
            var digit = c < 128 ? Lookup[c] : (sbyte)-1;
            if (digit < 0)
            {
                return false;
            }

            if (value > (ulong.MaxValue - (ulong)digit) / 62)
            {
                return false; // overflow
            }

            value = value * 62 + (ulong)digit;
        }

        return true;
    }

    public static bool IsBase62(char c) => c < 128 && Lookup[c] >= 0;

    private static sbyte[] BuildLookup()
    {
        var table = new sbyte[128];
        Array.Fill(table, (sbyte)-1);
        for (var i = 0; i < Alphabet.Length; i++)
        {
            table[Alphabet[i]] = (sbyte)i;
        }

        return table;
    }
}
