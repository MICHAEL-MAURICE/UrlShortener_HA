using System.Numerics;
using UrlShortener.Domain.Codes;
using UrlShortener.Domain.Links;

namespace UrlShortener.UnitTests;

public class Base62Tests
{
    [Theory]
    [InlineData(0UL, "0")]
    [InlineData(61UL, "z")]
    [InlineData(62UL, "10")]
    [InlineData(3_521_614_606_207UL, "zzzzzzz")] // 62^7 - 1: the largest 7-character code
    public void Encodes_known_values(ulong value, string expected) => Assert.Equal(expected, Base62.Encode(value));

    [Fact]
    public void Round_trips_and_is_case_sensitive()
    {
        foreach (var v in new ulong[] { 1, 12345, 9_999_999_999, ulong.MaxValue })
        {
            Assert.True(Base62.TryDecode(Base62.Encode(v), out var back));
            Assert.Equal(v, back);
        }

        Assert.True(Base62.TryDecode("abc", out var lower));
        Assert.True(Base62.TryDecode("ABC", out var upper));
        Assert.NotEqual(lower, upper);
        Assert.False(Base62.TryDecode("ab-c", out _));
    }

    [Fact]
    public void Pads_to_fixed_length() => Assert.Equal("0000001", Base62.Encode(1, 7));
}

public class IdBudgetTests
{
    [Fact]
    public void Seven_characters_hold_62_pow_7_ids_which_is_between_2_pow_41_and_2_pow_42()
    {
        Assert.Equal(IdSpace.Capacity, (ulong)BigInteger.Pow(62, 7));
        Assert.True(IdSpace.Capacity > 1UL << 41 && IdSpace.Capacity < 1UL << 42);
        // A 64-bit Snowflake ID would not fit: it needs 11 Base62 characters.
        Assert.Equal(11, Base62.Encode(ulong.MaxValue >> 1).Length);
    }

    [Fact]
    public void Region_slots_are_disjoint_and_cover_the_space()
    {
        for (var s = 0; s < IdSpace.RegionSlots - 1; s++)
        {
            Assert.Equal(IdSpace.SlotEnd(s), IdSpace.SlotStart(s + 1));
        }

        Assert.True(IdSpace.SlotEnd(IdSpace.RegionSlots - 1) <= IdSpace.Capacity);
    }
}

public class CodePermutationTests
{
    private readonly CodePermutation _p = new(0xC0FFEE);

    [Fact]
    public void Is_a_bijection_on_sampled_ids_and_always_yields_7_characters()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = Enumerable.Range(0, 50_000).Select(i => (ulong)i)
            .Concat(Enumerable.Range(0, 1000).Select(i => IdSpace.Capacity - 1 - (ulong)i))
            .Concat(Enumerable.Range(0, 1000).Select(i => IdSpace.SlotStart(3) + (ulong)i));
        foreach (var id in ids)
        {
            var code = _p.ToCode(id);
            Assert.Equal(IdSpace.CodeLength, code.Length);
            Assert.True(seen.Add(code), $"duplicate code for id {id}");
            Assert.Equal(id, _p.Unpermute(_p.Permute(id)));
        }
    }

    [Fact]
    public void Sequential_ids_do_not_produce_sequential_codes()
    {
        var a = _p.Permute(1000);
        var b = _p.Permute(1001);
        Assert.NotEqual(1UL, b > a ? b - a : a - b);
        Assert.NotEqual(_p.ToCode(1000)[..5], _p.ToCode(1001)[..5]);
    }

    [Fact]
    public void Different_keys_give_different_namespaces() => Assert.NotEqual(new CodePermutation(1).ToCode(5), new CodePermutation(2).ToCode(5));
}

public class ShortCodeRulesTests
{
    [Theory]
    [InlineData("my-launch")]
    [InlineData("Promo_2026")]
    [InlineData("abcd")]
    [InlineData("aZ09aZ0")] // 7-char Base62 aliases share the generated namespace (collisions are handled)
    public void Accepts_valid_aliases(string alias) => Assert.True(ShortCodeRules.ValidateAlias(alias).IsValid);

    [Theory]
    [InlineData("abc")]          // too short
    [InlineData("-start")]       // must start alphanumeric
    [InlineData("end_")]
    [InlineData("has space")]
    [InlineData("emoji😀x")]
    [InlineData("api")]
    [InlineData("API")]          // reserved words are case-insensitive
    [InlineData("Healthz")]
    [InlineData("metrics")]
    public void Rejects_invalid_or_reserved_aliases(string alias) => Assert.False(ShortCodeRules.ValidateAlias(alias).IsValid);

    [Fact]
    public void Rejects_overlong_alias() => Assert.False(ShortCodeRules.ValidateAlias(new string('a', 33)).IsValid);

    [Theory]
    [InlineData("abc1234", true)]
    [InlineData("a", true)]
    [InlineData("favicon.ico", false)]
    [InlineData("../etc", false)]
    [InlineData("", false)]
    public void Path_codes_are_screened_without_io(string code, bool valid) => Assert.Equal(valid, ShortCodeRules.IsValidPathCode(code));
}

public class DestinationUrlTests
{
    private static readonly string[] Own = ["sho.rt"];

    [Theory]
    [InlineData("https://example.com/a?b=c#d")]
    [InlineData("http://例え.jp/path")]
    [InlineData("https://8.8.8.8/")]
    public void Accepts_public_http_urls(string url) => Assert.True(DestinationUrl.Validate(url, Own).IsValid);

    [Theory]
    [InlineData("ftp://example.com/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("example.com/no-scheme")]
    [InlineData("")]
    public void Malformed_urls_are_invalid_not_blocked(string url)
    {
        var r = DestinationUrl.Validate(url, Own);
        Assert.False(r.IsValid);
        Assert.False(r.IsBlocked);
    }

    [Theory]
    [InlineData("http://localhost:8080/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://10.1.2.3/")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://[::1]/")]
    [InlineData("https://intranet/")]
    [InlineData("https://bank.example@evil.test/")]
    [InlineData("https://sho.rt/abc1234")]
    public void Unsafe_destinations_are_blocked(string url) => Assert.True(DestinationUrl.Validate(url, Own).IsBlocked);

    [Fact]
    public void Rejects_urls_over_2048_chars() => Assert.False(DestinationUrl.Validate("https://e.com/" + new string('a', 2048), Own).IsValid);
}

public class LifecycleRulesTests
{
    [Theory]
    [InlineData(LinkStatus.Disabled)]
    [InlineData(LinkStatus.Deleted)]
    [InlineData(LinkStatus.Archived)]
    public void Retired_links_can_never_become_active_again(LinkStatus from) =>
        Assert.False(LinkMapping.CanTransition(from, LinkStatus.Active, expired: false));

    [Fact]
    public void Active_links_archive_only_after_expiry()
    {
        Assert.False(LinkMapping.CanTransition(LinkStatus.Active, LinkStatus.Archived, expired: false));
        Assert.True(LinkMapping.CanTransition(LinkStatus.Active, LinkStatus.Archived, expired: true));
    }
}
