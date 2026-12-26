using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace Portaqor.Configuration;

/// <summary>
/// A secret in the configuration. It is read again after every change of the configuration, so a replaced secret works without a restart.
/// The value is never part of a message.
/// </summary>
internal sealed class Secret(IConfiguration configuration, string path)
{
    // Reading walks through all settings, and the redactor asks for every secret with every text.
    private volatile Known? _known;

    /// <summary>Full key path, for messages.</summary>
    public string Path { get; } = path;

    /// <summary>
    /// The current values: one for a plain setting, any number for a list. Empty entries are left out, so two credentials can be
    /// active while one is replaced.
    /// </summary>
    public IReadOnlyList<string> Values
    {
        get
        {
            if (_known is { Changed.HasChanged: false } known) return known.Values;
            // The token first: a change while reading then makes the next use read again.
            var changed = configuration.GetReloadToken();
            var section = configuration.GetSection(Path);
            var values = section.GetChildren().Select(child => child.Value).Prepend(section.Value);
            return (_known = new Known(changed, [.. values.OfType<string>().Where(value => value.Length > 0)])).Values;
        }
    }

    /// <summary>The first value. Throws when it was removed while the service runs.</summary>
    public string Value => Values is [var first, ..] ? first : throw new InvalidOperationException($"{Path} is empty.");

    public bool IsSet => Values.Count > 0;

    public override string ToString() => $"secret {Path}";

    private sealed record Known(IChangeToken Changed, IReadOnlyList<string> Values);
}
