using System.Globalization;
using System.Text.RegularExpressions;

namespace Portaqor.Testing;

/// <summary>What a <c>$filter</c> is evaluated against: a row or a metadata object.</summary>
internal interface IFilterTarget
{
    /// <summary>The value of a property path.</summary>
    object? Value(string path);

    /// <summary>A literal in the type of the property it is compared with.</summary>
    object? Convert(string path, string literal);

    /// <summary>The members of a collection, for <c>any</c>.</summary>
    IEnumerable<IFilterTarget> Members(string path);
}

/// <summary>The part of OData filters that clients of Dataverse use.</summary>
internal sealed partial class ODataFilter
{
    private delegate bool Test(IFilterTarget target);

    private readonly string _text;
    private readonly List<(string Text, int At)> _tokens = [];
    private int _next;
    private string _prefix = "";

    private ODataFilter(string text)
    {
        _text = text;
        var end = 0;
        foreach (Match match in Token().Matches(text))
        {
            if (text[end..match.Index].Trim().Length > 0) throw Unexpected(end);
            _tokens.Add((match.Value, match.Index));
            end = match.Index + match.Length;
        }
        if (text[end..].Trim().Length > 0) throw Unexpected(end);
    }

    public static Func<IFilterTarget, bool> Parse(string text)
    {
        var parser = new ODataFilter(text);
        var test = parser.Or();
        if (parser._next < parser._tokens.Count) throw parser.Unexpected(parser._tokens[parser._next].At);
        return target => test(target);
    }

    private DataverseError Unexpected(int at) => DataverseError.Syntax($"Syntax error at position {at} in '{_text}'.");

    private string? Peek => _next < _tokens.Count ? _tokens[_next].Text : null;

    private string Take(string? expected = null)
    {
        if (Peek is not { } token) throw DataverseError.Syntax($"Expression expected at position {_text.Length} in '{_text}'.");
        if (expected is not null && token != expected) throw Unexpected(_tokens[_next].At);
        _next++;
        return token;
    }

    private bool Accept(string token)
    {
        if (Peek != token) return false;
        _next++;
        return true;
    }

    private Test Or()
    {
        var left = And();
        while (Accept("or"))
        {
            var (a, b) = (left, And());
            left = target => a(target) || b(target);
        }
        return left;
    }

    private Test And()
    {
        var left = Unary();
        while (Accept("and"))
        {
            var (a, b) = (left, Unary());
            left = target => a(target) && b(target);
        }
        return left;
    }

    private Test Unary()
    {
        if (Accept("not"))
        {
            var inner = Unary();
            return target => !inner(target);
        }
        if (Accept("("))
        {
            var inner = Or();
            Take(")");
            return inner;
        }
        var name = Take();
        if (name is "contains" or "startswith" or "endswith" && Accept("("))
        {
            var path = Path(Take());
            Take(",");
            var part = Text(Take());
            Take(")");
            // In Dataverse these are LIKE conditions, so wildcards in the value count.
            var like = Values.Like(name switch { "contains" => $"%{part}%", "startswith" => $"{part}%", _ => $"%{part}" });
            return target => target.Value(path) is string text && like.IsMatch(text);
        }
        if (name == "Microsoft.Dynamics.CRM.In")
        {
            Take("(");
            Take("PropertyName");
            Take("=");
            var path = Path(Text(Take()));
            Take(",");
            Take("PropertyValues");
            Take("=");
            Take("[");
            var values = new List<string>();
            do values.Add(Text(Take())); while (Accept(","));
            Take("]");
            Take(")");
            return target => values.Exists(value => Values.Equals(target.Value(path), target.Convert(path, value)));
        }
        if (name.EndsWith("/any", StringComparison.Ordinal))
        {
            var path = Path(name[..^4]);
            Take("(");
            if (Accept(")")) return target => target.Members(path).Any();
            var (outer, variable) = (_prefix, Take());
            Take(":");
            _prefix = variable + "/";
            var inner = Or();
            _prefix = outer;
            Take(")");
            return target => target.Members(path).Any(member => inner(member));
        }
        return Comparison(Path(name));
    }

    private Test Comparison(string path)
    {
        // "statecode eq 0" and the short form of a yes/no property.
        if (Peek is null or ")" or "and" or "or") return target => target.Value(path) is true;
        var op = Take();
        var literal = Take();
        // An enumeration value is written as its type followed by the quoted name.
        if (literal.StartsWith("Microsoft.Dynamics.CRM.", StringComparison.Ordinal) && Peek is ['\'', ..]) literal = Take();
        if (literal == "null")
            return op switch
            {
                "eq" => target => target.Value(path) is null,
                "ne" => target => target.Value(path) is not null,
                _ => throw Unexpected(_tokens[_next - 1].At),
            };
        var text = Text(literal);
        return op switch
        {
            "eq" => target => Values.Equals(target.Value(path), target.Convert(path, text)),
            "ne" => target => !Values.Equals(target.Value(path), target.Convert(path, text)),
            "gt" => target => target.Value(path) is { } value && Values.Compare(value, target.Convert(path, text)) > 0,
            "ge" => target => target.Value(path) is { } value && Values.Compare(value, target.Convert(path, text)) >= 0,
            "lt" => target => target.Value(path) is { } value && Values.Compare(value, target.Convert(path, text)) < 0,
            "le" => target => target.Value(path) is { } value && Values.Compare(value, target.Convert(path, text)) <= 0,
            _ => throw Unexpected(_tokens[_next - 2].At),
        };
    }

    private string Path(string name) => _prefix.Length > 0 && name.StartsWith(_prefix, StringComparison.Ordinal) ? name[_prefix.Length..] : name;

    public static string Text(string literal) =>
        literal.Length > 1 && literal[0] == '\'' ? literal[1..^1].Replace("''", "'", StringComparison.Ordinal) : literal;

    [GeneratedRegex(@"'(?:[^']|'')*'|[A-Za-z0-9_.\-/$+]+(?::\d\d(?::[\dZ.+\-:]+)?)?|[(),=\[\]:]")]
    private static partial Regex Token();
}

/// <summary>Splits <c>$select=a;$expand=b(…)</c> and similar lists without breaking brackets or quoted text.</summary>
internal static class ODataText
{
    public static List<string> Split(string text, char separator)
    {
        var parts = new List<string>();
        var (depth, quoted, start) = (0, false, 0);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\'') quoted = !quoted;
            if (quoted) continue;
            if (text[i] is '(' or '[' or '{') depth++;
            else if (text[i] is ')' or ']' or '}') depth--;
            else if (text[i] == separator && depth == 0)
            {
                parts.Add(text[start..i].Trim());
                start = i + 1;
            }
        }
        parts.Add(text[start..].Trim());
        return parts;
    }

    /// <summary>Reads <c>name(options)</c> as the name and its options.</summary>
    public static (string Name, Dictionary<string, string> Options) Expand(string text)
    {
        var open = text.IndexOf('(', StringComparison.Ordinal);
        if (open < 0) return (text, []);
        if (text[^1] != ')') throw DataverseError.Syntax();
        return (text[..open], Split(text[(open + 1)..^1], ';').Select(option => option.Split('=', 2))
            .ToDictionary(pair => pair[0].Trim(), pair => pair.Length > 1 ? pair[1] : throw DataverseError.Syntax()));
    }

    public static int Positive(string name, string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
        ? number : throw DataverseError.Syntax($"Invalid value for {name} query option.");
}
