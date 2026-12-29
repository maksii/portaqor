using System.Net;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.Tests.Pipeline;

public sealed class LimitTests
{
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void The_limit_holds_for_every_minute_and_not_only_for_each_window()
    {
        var limiter = new CallLimiter<string>(_time);
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(10, Allowed(limiter, "ada", 20));

        // The next window has begun, and the ten calls are two seconds old.
        _time.Advance(TimeSpan.FromSeconds(2));
        Assert.InRange(Allowed(limiter, "ada", 20), 0, 1);
        Assert.Equal(10, Allowed(limiter, "ben", 20));

        _time.Advance(TimeSpan.FromSeconds(120));
        Assert.Equal(10, Allowed(limiter, "ada", 20));

        static int Allowed(CallLimiter<string> limiter, string who, int calls) => Enumerable.Range(0, calls).Count(_ => limiter.Take(who, 10) is null);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(60)]
    public void After_the_named_pause_a_call_is_allowed(int limit)
    {
        var random = new Random(7);
        var limiter = new CallLimiter<int>(_time);
        for (var i = 0; i < 300; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(random.Next(0, 90_000 / limit)));
            if (limiter.Take(1, limit) is not { } pause) continue;
            Assert.InRange(pause.TotalSeconds, 1, 120);
            _time.Advance(pause);
            Assert.Null(limiter.Take(1, limit));
        }
    }

    [Fact]
    public void Many_callers_share_one_count_when_the_memory_is_full()
    {
        var limiter = new CallLimiter<int>(_time, capacity: 100);
        for (var i = 0; i < 100; i++) Assert.Null(limiter.Take(i, 5));

        Assert.Equal(5, Enumerable.Range(1000, 500).Count(i => limiter.Take(i, 5) is null));
        // Those who were here before keep their own.
        Assert.Null(limiter.Take(7, 5));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(limiter.Take(5000, 5));
    }

    [Fact]
    public async Task Simultaneous_calls_are_counted_exactly()
    {
        var limiter = new CallLimiter<int>(_time);
        var allowed = 0;
        await Parallel.ForAsync(0, 10_000, TestContext.Current.CancellationToken, (_, _) =>
        {
            if (limiter.Take(1, 777) is null) Interlocked.Increment(ref allowed);
            return ValueTask.CompletedTask;
        });

        Assert.Equal(777, allowed);
    }

    [Theory]
    [InlineData("CAS-1")]
    [InlineData("cas-1")]
    [InlineData("  CAS-1\t")]
    [InlineData("ＣＡＳ-1")]
    [InlineData("CÀS-1")]
    [InlineData("CA\u0300S-1")]
    [InlineData("CAS\u200B-1")]
    [InlineData("C\u00ADAS-1")]
    [InlineData("CAS-1\0")]
    public void Spellings_that_dataverse_compares_as_equal_count_together(string reference) => Assert.Equal("CAS-1", PublicCalls.Normalize(reference));

    [Fact]
    public void Different_references_stay_different_and_an_empty_one_is_seen()
    {
        Assert.Equal("CAS 1", PublicCalls.Normalize("cas \u00A0 1"));
        Assert.NotEqual(PublicCalls.Normalize("CAS-1"), PublicCalls.Normalize("CAS-2"));
        foreach (var empty in new[] { null, "", " \t\u2003", "\u200B\u0301" }) Assert.Equal("", PublicCalls.Normalize(empty));
    }

    [Theory]
    [InlineData("198.51.100.7", "198.51.100.7")]
    [InlineData("::ffff:198.51.100.7", "198.51.100.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::", "2001:db8:1:2::/64")]
    public void One_connection_is_one_address(string address, string network) => Assert.Equal(network, PublicCalls.Network(IPAddress.Parse(address)));

    [Fact]
    public void A_visitors_key_has_256_random_bits()
    {
        Assert.True(RequestKeys.IsKey(System.Buffers.Text.Base64Url.EncodeToString([.. Enumerable.Range(0, 32).Select(i => (byte)(i * 7))]), ofVisitor: true));
        foreach (var wrong in new[]
        {
            null, "", new string('A', 43), new string('A', 42), "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ=", "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQR", "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOP+",
            // The last character has two bits that belong to nothing.
            "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPR",
        }) Assert.False(RequestKeys.IsKey(wrong, ofVisitor: true), wrong);

        Assert.True(RequestKeys.IsKey("0123456789abcdef", ofVisitor: false));
        Assert.True(RequestKeys.IsKey(new string('a', 128), ofVisitor: false));
        foreach (var wrong in new[] { null, "", "0123456789abcde", new string('a', 129), "0123456789abcdef ", "0123456789abcd%f" }) Assert.False(RequestKeys.IsKey(wrong, ofVisitor: false), wrong);
    }

    // Existing request keys, scheduled work and exclusive locks must still match after an upgrade.
    [Theory]
    [InlineData(0, "5D3394A1CCB0BD648667354CD6BF3701448D6F7C81E4CCE512A173808451F9B0")]
    [InlineData(498, "A73B9EF5076FC6E378397FEE1BE1D403ED9B3546897029CF8F4F92295F47B7B2")]
    [InlineData(499, "99B3AB816B48565F7FBFB26331156CA6D7240B72D2DD7541184DCFA18F00C89C")]
    [InlineData(500, "9FB99E91693CB6556FCD9C8D44907D59CA5363322036595B1247E93A2EF19B9E")]
    [InlineData(4096, "299C4F64F1F4DCFB45BE5C5409C28BFC4A3D30ED19C80619D4BEDCE3170887BA")]
    public void Small_and_large_keys_keep_the_same_framing(int count, string expected)
    {
        string[] fields = ["é", "", new string('A', count)];
        var bytes = Array.ConvertAll(fields, System.Text.Encoding.UTF8.GetBytes);
        Assert.Equal(expected, Convert.ToHexString(KeyHash.Of(fields)));
        Assert.Equal(expected, Convert.ToHexString(KeyHash.Of(bytes)));
    }

    [Fact]
    public void Moved_borders_give_another_hash()
    {
        Assert.Equal(KeyHash.Of("a", "bc"), KeyHash.Of("a", "bc"));
        Assert.NotEqual(KeyHash.Of("a", "bc"), KeyHash.Of("ab", "c"));
        Assert.NotEqual(KeyHash.Of("a", ""), KeyHash.Of("a"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("0-preview.1")]
    public void Only_the_current_and_previous_client_lines_are_supported(string patch)
    {
        Assert.True(ClientVersions.IsSupported($"1.1.{patch}"));
        Assert.True(ClientVersions.IsSupported($"1.0.{patch}"));
        // Synthetic versions exercise major and minor boundaries independently of published artifacts.
        foreach (var minor in new[] { 0, 1, 9, 99 })
            Assert.False(ClientVersions.IsSupported($"0.{minor}.{patch}"));
        Assert.False(ClientVersions.IsSupported($"1.2.{patch}"));
    }

    /// <summary>The numbers move with every release. This fails when somebody forgets the constant.</summary>
    [Fact]
    public void The_client_of_this_repository_is_supported()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Portaqor.slnx"))) folder = folder.Parent!;
        using var package = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(folder.FullName, "src", "client", "package.json")));
        var version = package.RootElement.GetProperty("version").GetString()!;

        Assert.True(ClientVersions.IsSupported(version), version);
        Assert.StartsWith($"{ClientVersions.Current}.", version, StringComparison.Ordinal);
    }
}
