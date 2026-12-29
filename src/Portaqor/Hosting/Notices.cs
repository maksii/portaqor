using Microsoft.Extensions.Logging;
using Portaqor.Configuration;

namespace Portaqor.Hosting;

/// <summary>
/// What staff should know about this instance and repair: a certificate that ends soon, a permission that is ignored, a check that waits.
/// The staff page shows it. Singleton, safe for concurrent use.
/// </summary>
internal sealed partial class Notices(ILogger<Notices> logger)
{
    private readonly Lock _lock = new();
    private readonly SortedDictionary<string, IReadOnlyList<string>> _texts = [with(StringComparer.Ordinal)];
    private readonly SortedDictionary<string, IReadOnlyList<string>> _unused = [with(StringComparer.Ordinal)];

    /// <summary>Everything that still holds, by source.</summary>
    public IReadOnlyList<(string Source, string Text)> Current
    {
        get
        {
            lock (_lock) return [.. from entry in _texts from text in entry.Value select (entry.Key, text)];
        }
    }

    /// <summary>True as well, but about something that no registration uses. Nobody has to act on it.</summary>
    public IReadOnlyList<(string Source, string Text)> Unused
    {
        get
        {
            lock (_lock) return [.. from entry in _unused from text in entry.Value select (entry.Key, text)];
        }
    }

    /// <summary>
    /// Replaces everything that this source has said before, so what is repaired disappears. Only new texts are logged, so it can be called
    /// at every refresh.
    /// </summary>
    /// <param name="source">Such as <c>keys/customers</c>.</param>
    /// <param name="texts">With names and IDs, never with secrets or content.</param>
    /// <param name="environment">For the line of the log. Null when the texts are about no one environment.</param>
    /// <param name="site">As <paramref name="environment"/>, for one portal.</param>
    /// <param name="unused">Texts for <see cref="Unused"/>.</param>
    public void Set(string source, IReadOnlyCollection<string> texts, EnvironmentRuntime? environment, SiteRuntime? site = null, IReadOnlyCollection<string>? unused = null)
    {
        List<string> added, others;
        lock (_lock)
        {
            added = [.. texts.Except(_texts.GetValueOrDefault(source, []), StringComparer.Ordinal)];
            if (texts.Count == 0) _texts.Remove(source);
            else _texts[source] = [.. texts];
            others = [.. (unused ?? []).Except(_unused.GetValueOrDefault(source, []), StringComparer.Ordinal)];
            if (unused is null or { Count: 0 }) _unused.Remove(source);
            else _unused[source] = [.. unused];
        }

        foreach (var text in added) LogNotice(logger, LogLevel.Warning, source, text, environment?.Name ?? "-", site?.Name ?? "-");
        foreach (var text in others) LogNotice(logger, LogLevel.Information, source, text, environment?.Name ?? "-", site?.Name ?? "-");
    }

    [LoggerMessage(Message = "{Source}: {Text} Environment {Environment}, site {Site}.")]
    private static partial void LogNotice(ILogger logger, LogLevel level, string source, string text, string environment, string site);
}
