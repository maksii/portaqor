using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Pipeline;

/// <summary>
/// The limits of public registrations. Singleton, safe for concurrent use.
/// </summary>
internal sealed class PublicCalls(PortaqorSettings settings, SharedCounters counters, TimeProvider time) : IDisposable
{
    /// <summary>Calls that one instance is meant to run at once. The configured share of them is for visitors.</summary>
    private const int CallsAtOnce = 500;

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private readonly CallLimiter<string> _addresses = new(time);
    private readonly SemaphoreSlim _slots = new(Places(settings));

    /// <summary>The uploads under way of each network, and how many there are in all.</summary>
    private readonly Dictionary<string, int> _uploads = new(StringComparer.Ordinal);

    private int _uploading;

    /// <summary>The first limit for everybody without a token. It costs nothing, so it stands before everything that does.</summary>
    /// <returns>Null when the call is allowed, else how long to wait.</returns>
    public TimeSpan? TakeAddress(IPAddress? address) => _addresses.Take(Network(address), settings.Limits.PublicPerAddressPerMinute);

    /// <summary>One of the places for running public calls, or null when all are taken. Release it with <see cref="Leave"/>.</summary>
    public bool TryEnter() => _slots.Wait(0);

    public void Leave() => _slots.Release();

    /// <summary>
    /// The right to send a file with a public call, held until the call ends. Uploads have half as many as there are places, and one address a
    /// tenth of those, so an upload that stands still can never use them all. Null when the share is taken.
    /// </summary>
    public IDisposable? TryUpload(IPAddress? address)
    {
        var network = Network(address);
        var all = Math.Max(1, Places(settings) / 2);
        lock (_uploads)
        {
            var own = _uploads.GetValueOrDefault(network);
            if (_uploading >= all || own >= Math.Max(1, all / 10)) return null;
            _uploads[network] = own + 1;
            _uploading++;
        }

        return new Upload(this, network);
    }

    private static int Places(PortaqorSettings settings) => Math.Max(1, CallsAtOnce * settings.Limits.PublicCapacityPercent / 100);

    /// <summary>The declared limit for one address, over all instances.</summary>
    /// <returns>Null when the call is allowed, else how long to wait.</returns>
    public Task<TimeSpan?> CountAddressAsync(SiteRuntime site, CallDefinition definition, IPAddress? address, CancellationToken cancellationToken) =>
        counters.HitAsync(
            KeyHash.Of("address", site.Environment.Name, site.Name, definition.Label, Network(address)), Minute, definition.Public!.Limits.PerAddressPerMinute, cancellationToken);

    /// <summary>
    /// The declared limit for guesses about one record. Every call counts, before anybody knows whether the guess is right: a limit for wrong
    /// guesses only would tell which one was.
    /// </summary>
    public async Task CountReferenceAsync(CallState call, object input, CancellationToken cancellationToken)
    {
        var rule = call.Definition!.Public!;
        var reference = Normalize(rule.Reference(input));
        if (reference.Length == 0) throw PortaqorException.InvalidField("$", "The field that identifies the record is empty.");
        var key = KeyHash.Of("reference", call.Site.Environment.Name, call.Site.Name, call.Definition.Label, reference, Network(call.ClientAddress));
        if (await counters.HitAsync(key, Hour, rule.Limits.PerReferencePerHour, cancellationToken) is { } pause)
            throw new PortaqorException(ErrorCode.Limited, "Too many calls for one record from one address.") { RetryAfter = pause };
    }

    /// <summary>
    /// Waits until a multiple of the configured time has passed since the start of the call. All failures then take equally long, so the time
    /// does not tell why a call was refused.
    /// </summary>
    public async Task HideTimeAsync(CallTimings timings, CancellationToken cancellationToken)
    {
        var step = settings.Limits.FailedPublicCall;
        var steps = Math.Max(1, Math.Ceiling(timings.Elapsed / step));
        var left = (step * steps) - timings.Elapsed;
        if (left > TimeSpan.Zero) await Task.Delay(left, time, cancellationToken);
    }

    public void Dispose() => _slots.Dispose();

    /// <summary>
    /// One text for all spellings that Dataverse compares as equal. Its collation ignores case, accents and invisible characters, so without
    /// this every spelling had a limit of its own. Only for counting.
    /// </summary>
    public static string Normalize(string? reference)
    {
        var text = new StringBuilder();
        foreach (var rune in (reference ?? "").Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator:
                case UnicodeCategory.Control when Rune.IsWhiteSpace(rune):
                    if (text.Length > 0 && text[^1] != ' ') text.Append(' ');
                    break;
                case UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Control or UnicodeCategory.Format:
                    break;
                default:
                    text.Append(Rune.ToUpperInvariant(rune));
                    break;
            }
        }

        return text.ToString().TrimEnd(' ');
    }

    /// <summary>
    /// What counts as one address: IPv4 as it is, also when it is written as IPv6, and the first half of IPv6, because one connection has 2^64
    /// addresses.
    /// </summary>
    public static string Network(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily is not AddressFamily.InterNetworkV6) return address.ToString();
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        return $"{new IPAddress(bytes)}/64";
    }

    private sealed class Upload(PublicCalls calls, string network) : IDisposable
    {
        public void Dispose()
        {
            lock (calls._uploads)
            {
                if (--calls._uploads[network] == 0) calls._uploads.Remove(network);
                calls._uploading--;
            }
        }
    }
}
