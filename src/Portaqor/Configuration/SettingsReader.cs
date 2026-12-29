using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Portaqor.Configuration;

/// <summary>What reading the settings has found, shared by the readers of all sections.</summary>
internal sealed class SettingsFindings(List<string> problems, IReadOnlyList<RenamedSetting> renamed)
{
    public List<string> Problems => problems;

    public IReadOnlyList<RenamedSetting> Renamed => renamed;

    public List<Secret> Secrets { get; } = [];

    public HashSet<string> Warnings { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Reads one section and remembers which keys it asked for. Every mistake becomes a problem with the full key path; a default is
/// then returned, so that all mistakes are found in one start.
/// </summary>
/// <remarks>.NET's own binder stops at the first mistake and does not name the key.</remarks>
internal sealed class SettingsReader(IConfiguration root, string path, SettingsFindings findings)
{
    private readonly IConfigurationSection _section = root.GetSection(path);
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    public string Path => path;

    /// <summary>The value of the section itself, for an entry of a list that can be a text or an object.</summary>
    public string? Value => string.IsNullOrWhiteSpace(_section.Value) ? null : _section.Value;

    public bool Has(string key) => Use(key).Exists();

    /// <summary>Adds a problem about one key of this section.</summary>
    public void Problem(string key, string message) => findings.Problems.Add($"{path}:{key} {message}");

    public string? Text(string key, bool required = false)
    {
        var text = Use(key).Value;
        if (!string.IsNullOrWhiteSpace(text)) return text;
        if (required) Problem(key, "is required.");
        return null;
    }

    /// <summary>One text, or a list of texts.</summary>
    public IReadOnlyList<string> Texts(string key, bool required = false)
    {
        var section = Use(key);
        var texts = section.GetChildren().Select(child => child.Value).Prepend(section.Value).OfType<string>().Where(text => !string.IsNullOrWhiteSpace(text)).ToList();
        if (required && texts.Count == 0) Problem(key, "is required.");
        return texts;
    }

    /// <summary>A closed set of policy names. An explicit empty list must never enable everything.</summary>
    public IReadOnlySet<string> Choices(string key, string[] allowed, bool defaultAll = false)
    {
        var section = Use(key);
        if (defaultAll && !_section.GetChildren().Any(child => child.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
            return allowed.ToHashSet(StringComparer.Ordinal);

        HashSet<string> chosen = [with(StringComparer.Ordinal)];
        if (section.Value is { } single && !string.IsNullOrWhiteSpace(single)) Add(single);
        foreach (var child in section.GetChildren())
        {
            if (child.Value is null || child.GetChildren().Any()) Problem(key, "must contain only names.");
            else Add(child.Value);
        }

        return chosen;

        void Add(string name)
        {
            if (!allowed.Contains(name, StringComparer.Ordinal) || !chosen.Add(name))
                Problem(key, $"must use each name at most once from {string.Join(", ", allowed)}.");
        }
    }

    public bool Flag(string key) => Parse(key, false, text => bool.TryParse(text, out var value) ? value : null, "must be true or false.");

    public int Number(string key, int otherwise, int least = 1, int most = int.MaxValue) => Parse(
        key,
        otherwise,
        text => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= least && value <= most ? value : null,
        most == int.MaxValue ? $"must be a whole number, {least} or more." : $"must be a whole number from {least} to {most}.");

    public TimeSpan Duration(string key, TimeSpan otherwise, TimeSpan least, TimeSpan most) => Parse(
        key,
        otherwise,
        text => TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out var value) && value >= least && value <= most ? value : null,
        $"must be a duration written as [days.]hours:minutes:seconds, from {least:c} to {most:c}.");

    public Guid Id(string key) => RequiredValue<Guid>(
        key, text => Guid.TryParseExact(text, "D", out var value) && value != Guid.Empty ? value : null, "must be a GUID with hyphens that is not empty.");

    public Guid Id(string key, Guid otherwise) => Text(key) is null ? otherwise : Id(key);

    public TEnum Choice<TEnum>(string key) where TEnum : struct, Enum => RequiredValue<TEnum>(key, Named<TEnum>, OneOf<TEnum>());

    public TEnum Choice<TEnum>(string key, TEnum otherwise) where TEnum : struct, Enum => Parse(key, otherwise, Named<TEnum>, OneOf<TEnum>());

    private static TEnum? Named<TEnum>(string text) where TEnum : struct, Enum =>
        Enum.GetNames<TEnum>().Contains(text, StringComparer.OrdinalIgnoreCase) ? Enum.Parse<TEnum>(text, ignoreCase: true) : null;

    private static string OneOf<TEnum>() where TEnum : struct, Enum => $"must be one of: {string.Join(", ", Enum.GetNames<TEnum>())}.";

    public DateOnly? Date(string key) => Text(key) is not { } text ? null
        : DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
        : Failed<DateOnly?>(key, "must be a date such as 2027-05-01.");

    /// <summary>
    /// An absolute address without user, query and fragment. Plain HTTP is accepted only for this machine, or when the caller says
    /// so.
    /// </summary>
    public Uri? Address(string key, bool required = false, bool allowHttp = false)
    {
        if (Text(key, required) is not { } text) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var address) || address.Scheme is not ("https" or "http")
            || address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0)
            return Failed<Uri?>(key, "must be an absolute https address without user, query and fragment.");
        return address.Scheme == "http" && !address.IsLoopback && !allowHttp ? Failed<Uri?>(key, "must use https.") : address;
    }

    /// <summary>A secret, or a list of secrets. The value is not kept.</summary>
    public Secret Secret(string key, bool required = false)
    {
        var secret = Known(Use(key).Path);
        if (required && !secret.IsSet) Problem(key, "is required.");
        return secret;
    }

    /// <summary>A section of its own. The caller must call <see cref="Finish"/> on it.</summary>
    public SettingsReader Section(string key) => new(root, Use(key).Path, findings);

    /// <summary>The named entries of a section, such as <c>Sites:customers</c>.</summary>
    public IReadOnlyList<(string Name, SettingsReader Reader)> Named(string key)
    {
        var entries = Use(key).GetChildren().ToList();
        foreach (var entry in entries.Where(entry => !Names.IsRegistration(entry.Key)))
            findings.Problems.Add($"{entry.Path} is not a valid name. Use {Names.RegistrationForm}.");
        return [.. entries.Select(entry => (entry.Key, new SettingsReader(root, entry.Path, findings)))];
    }

    /// <summary>Every key of this section with its text, for a section whose keys are names from elsewhere. An entry without a text is a problem.</summary>
    public IReadOnlyList<(string Key, string Text)> Values() =>
        [.. from child in _section.GetChildren().ToList() let text = Text(child.Key, required: true) where text is not null select (child.Key, text)];

    /// <summary>The entries of a list.</summary>
    public IReadOnlyList<SettingsReader> Items(string key) =>
        [.. Use(key).GetChildren().Select(entry => new SettingsReader(root, entry.Path, findings))];

    /// <summary>Reports every key that nobody asked for. Call it after the last read.</summary>
    public void Finish()
    {
        foreach (var child in _section.GetChildren().Where(child => !_known.Contains(child.Key))) findings.Problems.Add($"{child.Path} is not a known setting.");
    }

    private Secret Known(string secretPath)
    {
        var secret = new Secret(root, secretPath);
        findings.Secrets.Add(secret);
        return secret;
    }

    /// <summary>The section of a key, or that of its old name while only the old one is written.</summary>
    private IConfigurationSection Use(string key)
    {
        _known.Add(key);
        var section = _section.GetSection(key);
        foreach (var renamed in findings.Renamed.Where(renamed => renamed.New == key && renamed.IsIn(path)))
        {
            var former = _section.GetSection(renamed.Old);
            if (!former.Exists()) continue;
            _known.Add(renamed.Old);
            // The same text every time the key is asked for, and the lists are without doubles.
            if (section.Exists()) findings.Problems.Add($"{former.Path} is the old name of {section.Path}. Use only {section.Path}.");
            else
            {
                findings.Warnings.Add($"{former.Path} is now called {section.Path}. The old name works until the next version.");
                return former;
            }
        }

        return section;
    }

    private T RequiredValue<T>(string key, Func<string, T?> parse, string message) where T : struct =>
        Text(key, required: true) is { } text ? parse(text) ?? Failed<T>(key, message) : default;

    private T Parse<T>(string key, T otherwise, Func<string, T?> parse, string message) where T : struct =>
        Text(key) is not { } text ? otherwise : parse(text) ?? Failed(key, message, otherwise);

    private T? Failed<T>(string key, string message, T? otherwise = default)
    {
        Problem(key, message);
        return otherwise;
    }
}
