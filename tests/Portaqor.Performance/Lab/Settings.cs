using System.Globalization;

namespace Portaqor.Performance.Lab;

/// <summary>
/// The settings of one run: those of the lab, then those of the scenario, then those of the command line. All of them are stored with the result, and
/// runs are compared only when they are equal.
/// </summary>
internal sealed class Settings
{
    public static readonly IReadOnlyDictionary<string, string> Defaults = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["instances"] = "1",
        ["cpus"] = "2",
        ["memory"] = "4g",
        ["postgres"] = "postgres:18-alpine",
        // Milliseconds that the fake Dataverse takes for every request, and the parallel requests that it recommends.
        ["delay"] = "20",
        ["dop"] = "52",
        ["contacts"] = "500",
        ["items"] = "2",
        // Characters of the messages and of the text column of each row.
        ["payload"] = "2048",
        ["warmup"] = "15s",
        ["duration"] = "60s",
        // Portals of the organization: 1 or 2.
        ["sites"] = "1",
    };

    private readonly Dictionary<string, string> _values;

    private Settings(Dictionary<string, string> values, Dictionary<string, string> instance, string? slow)
    {
        _values = values;
        Instance = instance;
        Slow = slow;
    }

    /// <summary>Settings of the instances, given as <c>env.NAME=value</c>, such as <c>env.Portaqor__Limits__PerMinute=600</c>.</summary>
    public IReadOnlyDictionary<string, string> Instance { get; }

    /// <summary>Milliseconds that the host adds on purpose to every operation, or null.</summary>
    public string? Slow { get; }

    /// <summary>For a separate bare control at the rates of an earlier product run.</summary>
    public double? ProductCapacity { get; private init; }

    public string this[string name] => _values[name];

    public int Number(string name) => int.Parse(_values[name], CultureInfo.InvariantCulture);

    public TimeSpan Time(string name) => Duration(_values[name]);

    /// <summary>The settings <c>prefix.NAME</c>, without the prefix.</summary>
    public IEnumerable<KeyValuePair<string, string>> Prefixed(string prefix) => _values
        .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(entry => KeyValuePair.Create(entry.Key[prefix.Length..], entry.Value));

    /// <summary>A number with <c>ms</c>, <c>s</c>, <c>m</c> or <c>h</c>.</summary>
    public static TimeSpan Duration(string text)
    {
        foreach (var (unit, factor) in new[] { ("ms", 0.001), ("s", 1d), ("m", 60d), ("h", 3600d) })
            if (text.EndsWith(unit, StringComparison.Ordinal) && double.TryParse(text[..^unit.Length], CultureInfo.InvariantCulture, out var number))
                return TimeSpan.FromSeconds(number * factor);
        throw new FormatException($"'{text}' is no time such as 90s or 10m.");
    }

    /// <summary>What is stored: every setting, and those of the instances with <c>env.</c> in front.</summary>
    public IReadOnlyDictionary<string, string> All =>
        _values.Concat(Instance.Select(entry => KeyValuePair.Create($"env.{entry.Key}", entry.Value))).ToDictionary(StringComparer.Ordinal);

    /// <param name="scenario">Its settings.</param>
    /// <param name="given">From the command line, without those of the runner.</param>
    public static Settings Create(IReadOnlyDictionary<string, string> scenario, IReadOnlyDictionary<string, string> given)
    {
        var values = new Dictionary<string, string>(Defaults, StringComparer.Ordinal);
        var instance = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in scenario)
        {
            if (name.StartsWith("env.", StringComparison.Ordinal)) instance[name["env.".Length..]] = value;
            else values[name] = value;
        }

        string? slow = null;
        foreach (var (name, value) in given)
        {
            if (name.StartsWith("env.", StringComparison.Ordinal)) instance[name["env.".Length..]] = value;
            else if (name == "slow") slow = value;
            else if (name == "productcapacity" && scenario.ContainsKey("target")) values[name] = value;
            else if (name == "immediate" && scenario.GetValueOrDefault("steps") is { Length: > 0 }) values[name] = bool.Parse(value) ? "true" : "false";
            // pg.NAME is a setting of PostgreSQL, dv.NAME of the fake Dataverse.
            else if (values.ContainsKey(name) || name.StartsWith("pg.", StringComparison.Ordinal) || name.StartsWith("dv.", StringComparison.Ordinal)) values[name] = value;
            else throw new ArgumentException($"There is no setting '{name}'. This scenario has: {string.Join(", ", values.Keys)}, env.NAME and slow.");
        }

        if (Duration(values["duration"]) > TimeSpan.FromHours(1)) throw new ArgumentException("No run is longer than one hour.");
        if (values.GetValueOrDefault("steps") is { Length: > 0 } && (Duration(values["step"]) <= TimeSpan.Zero || Duration(values["recovery"]) <= TimeSpan.Zero))
            throw new ArgumentException("Stream stress requires positive step and recovery times.");
        if (!values.TryGetValue("productcapacity", out var text)) return new Settings(values, instance, slow);
        if (values["target"] != "bare" || values["mix"] != "ping:1" || values["callers"] != "0")
            throw new ArgumentException("productcapacity requires overload with target=bare, mix=ping:1 and callers=0.");
        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var capacity)
            || !double.IsFinite(capacity) || capacity * 0.7 < 1 || capacity * 3 > int.MaxValue)
            throw new ArgumentException("productcapacity must give positive normal and overload arrival rates that fit in an integer.");
        return new Settings(values, instance, slow) { ProductCapacity = capacity };
    }
}
