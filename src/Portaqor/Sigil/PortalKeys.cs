using System.Collections.Frozen;
using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Sigil;

/// <summary>A pinned key of a portal.</summary>
/// <remarks>
/// <c>Path</c>: Key path in the configuration, for messages.<br/>
/// <c>Fingerprint</c>: SHA-256 of the public key.<br/>
/// <c>EndsAt</c>: End of the certificate, or the configured end of a bare key. Null when nobody knows it.
/// </remarks>
internal sealed record PinnedKey(string Path, string Fingerprint, SecurityKey Key, DateTimeOffset? EndsAt);

/// <summary>
/// The pinned keys of all sites. They are read once, before the service accepts calls: a new key is pinned with a new configuration and a
/// restart, one instance after the other, while the old key still works. Singleton, safe for concurrent use.
/// </summary>
internal sealed class PortalKeys(SiteRegistry sites, IHostEnvironment host, TimeProvider time)
{
    private static readonly int[] WarnDays = [14, 30];

    private volatile FrozenDictionary<SiteRuntime, IReadOnlyList<PinnedKey>> _keys = FrozenDictionary<SiteRuntime, IReadOnlyList<PinnedKey>>.Empty;

    /// <summary>Empty before <see cref="LoadAsync"/>.</summary>
    public IReadOnlyList<PinnedKey> Of(SiteRuntime site) => _keys.GetValueOrDefault(site, []);

    /// <summary>Reads every file and reports the ones that cannot be used. Then no key counts.</summary>
    public async Task LoadAsync(StartupReport report, CancellationToken cancellationToken)
    {
        var keys = new Dictionary<SiteRuntime, IReadOnlyList<PinnedKey>>();
        var failed = false;
        foreach (var site in sites.Sites)
        {
            var own = new List<PinnedKey>();
            foreach (var settings in site.Settings.PublicKeys)
            {
                try
                {
                    own.Add(await ReadAsync(settings, cancellationToken));
                }
                catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException)
                {
                    failed = true;
                    report.Error(exception is FormatException ? $"{settings.Path}: '{settings.File}' {exception.Message}." : $"{settings.Path}: '{settings.File}' cannot be read: {exception.Message}");
                }
            }

            keys.Add(site, own);
        }

        if (!failed) _keys = keys.ToFrozenDictionary();
    }

    /// <summary>For <see cref="Notices.Set"/>.</summary>
    public static string Source(SiteRuntime site) => $"keys/{site.Name}";

    /// <summary>Keys that end soon, have ended, or have no known end.</summary>
    public IReadOnlyCollection<string> Warnings(SiteRuntime site) => [.. Of(site).Select(Warning).OfType<string>()];

    private string? Warning(PinnedKey key)
    {
        if (key.EndsAt is not { } end) return $"{key.Path} has a key without an end date, so nobody is warned before it ends. Add ExpiresOn, or use the file of the certificate.";
        var left = end - time.GetUtcNow();
        var day = end.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        if (left <= TimeSpan.Zero) return $"The key in {key.Path} ended on {day} and is not accepted any more. Remove it when its successor is pinned.";
        foreach (var days in WarnDays)
        {
            if (left <= TimeSpan.FromDays(days)) return $"The key in {key.Path} ends on {day}, in less than {days} days. Pin the next key first, and then replace the portal's certificate.";
        }

        return null;
    }

    private async Task<PinnedKey> ReadAsync(PublicKeySettings settings, CancellationToken cancellationToken)
    {
        var file = new System.IO.FileInfo(Path.Combine(host.ContentRootPath, settings.File));
        if (file.Exists && file.Length > PublicKeyFile.MaxLength) throw new FormatException("is too large for a public key");
        var (key, endsAt) = PublicKeyFile.Read(await File.ReadAllTextAsync(file.FullName, cancellationToken));
        var fingerprint = PublicKeyFile.Fingerprint(key);
        // The whole last day counts.
        endsAt ??= settings.ExpiresOn is { } last ? new DateTimeOffset(last.AddDays(1), TimeOnly.MinValue, TimeSpan.Zero) : null;
        return new PinnedKey(settings.Path, fingerprint, new RsaSecurityKey(key) { KeyId = fingerprint }, endsAt);
    }
}
