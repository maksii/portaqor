using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Tether;
using Portaqor.TestKit;

namespace Portaqor.Tests.Tether;

/// <summary>What a page token accepts.</summary>
public sealed class PageTokenTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly byte[] _scope = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    private PageTokens Tokens => new(_keys, _time);

    private void IsInvalid(string token, byte[]? scope = null) =>
        Assert.Equal(ErrorCode.Invalid, Assert.Throws<PortaqorException>(() => Tokens.Read(scope ?? _scope, token, 50)).Code);

    [Fact]
    public void Every_changed_bit_is_refused()
    {
        var token = Tokens.Write(_scope, new QueryPage(50, 3, "<cookie/>"));
        Assert.Equal(new QueryPage(50, 3, "<cookie/>"), Tokens.Read(_scope, token, 50));

        var bytes = WebEncoders.Base64UrlDecode(token);
        for (var i = 0; i < bytes.Length * 8; i++)
        {
            bytes[i / 8] ^= (byte)(1 << (i % 8));
            IsInvalid(WebEncoders.Base64UrlEncode(bytes));
            bytes[i / 8] ^= (byte)(1 << (i % 8));
        }

        for (var length = 0; length < token.Length; length++) IsInvalid(token[..length]);
        for (var i = 0; i < 32; i++)
        {
            var scope = _scope.ToArray();
            scope[i] ^= 1;
            IsInvalid(token, scope);
        }
    }

    [Fact]
    public void A_token_ends_after_a_day_and_belongs_to_these_keys_and_this_purpose()
    {
        var token = Tokens.Write(_scope, new QueryPage(50, 2, null));
        Assert.Null(Tokens.Read(_scope, token, 50).Cookie);

        Assert.Throws<PortaqorException>(() => new PageTokens(new EphemeralDataProtectionProvider(), _time).Read(_scope, token, 50));
        var other = _keys.CreateProtector("Portaqor.Other.v1").Protect(_keys.CreateProtector("Portaqor.PageToken.v1").Unprotect(WebEncoders.Base64UrlDecode(token)));
        IsInvalid(WebEncoders.Base64UrlEncode(other));

        _time.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));
        Tokens.Read(_scope, token, 50);
        _time.Advance(TimeSpan.FromSeconds(2));
        IsInvalid(token);
        // From the future: made by nobody.
        var early = new PageTokens(_keys, new FakeTimeProvider(_time.GetUtcNow().AddHours(1))).Write(_scope, new QueryPage(50, 2));
        IsInvalid(early);
    }

    [Fact]
    public void A_long_cookie_is_left_out_and_the_first_page_has_no_token()
    {
        var token = Tokens.Write(_scope, new QueryPage(50, 9, new string('x', 10_000)));
        Assert.True(token.Length <= 8192);
        Assert.Equal(new QueryPage(50, 9), Tokens.Read(_scope, token, 50));

        IsInvalid(Tokens.Write(_scope, new QueryPage(50, 1)));
        IsInvalid(Tokens.Write(_scope, new QueryPage(50, -2)));
    }
}
