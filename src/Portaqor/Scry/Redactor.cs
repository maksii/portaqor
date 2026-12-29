using System.Data.Common;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Npgsql;
using Portaqor.Configuration;
using Portaqor.Storage;

namespace Portaqor.Scry;

/// <inheritdoc cref="IRedactor"/>
internal sealed partial class Redactor(PortaqorSettings settings) : IRedactor
{
    /// <summary>Longest result of <see cref="IRedactor.Redact"/>.</summary>
    public const int LongestText = 4000;

    private const int LongestDescription = 3 * LongestText;
    private const int LongestStack = 3000;
    private const int MostCauses = 5;

    // Shorter values are common words and numbers. Replacing them would destroy every text.
    private const int ShortestSecret = 8;

    private const string Removed = "[removed]";

    // Without backtracking the time only grows with the length of the text, whatever is in it.
    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static readonly Regex Blocks = new(@"-----BEGIN [^-]{1,60}-----[\s\S]*?(-----END [^-]{1,60}-----|\z)", Options);

    // Tokens in three or five parts, headers with credentials, and secrets of webhooks.
    private static readonly Regex Tokens = new(@"\beyJ[a-z0-9_-]+\.[a-z0-9_-]+\.[a-z0-9_.-]*|\b(Bearer|Basic)\s+[a-z0-9._~+/=-]{8,}|\bwhsec_[a-z0-9+/=_-]+", Options);

    // User information of an address: scheme://name:password@host. The name goes too, because some services take a token there. Neither part contains
    // a slash or an at sign, unless the writer forgot to encode it: then everything up to the last one before the path is removed.
    private static readonly Regex UserInfo = new(@"\b(?<scheme>[a-z][a-z0-9+.-]*:(\\?/){2})[^\s/\\""'<>]+@", Options | RegexOptions.ExplicitCapture);

    // A visitor's idempotency key also opens the public job and its stream.
    private const string SecretName = @"password|passwd|pwd|passphrase|(shared)?access[_-]?(key|token|signature)|(account|api|idempotency|job|portaqor)[_-]?key|portaqor-job-key|__host-portaqor-staff"
        + @"|(client|app)?[_-]?secret|((id|refresh|request)[_-]?)?token|sig";

    // Quoted values can contain escaped or doubled quotes. Inside another JSON string the delimiter
    // itself is escaped, so discard the rest rather than guessing which quote ends the value.
    private const string SecretValue = """
        (?:\\+(?:["']|u0022)[\s\S]*|"(?:[^"\\]|\\[\s\S]|"")*(?:"|\\?\z)|'(?:[^'\\]|\\[\s\S]|'')*(?:'|\\?\z)|[^\s;"'<>]+)
        """;
    private static readonly Regex Named = new(
        @"(?:\b|\\+u0022)(?<name>" + SecretName + @")(?<sign>(?:\\*[""']|\\+u0022)?\s*[=:]\s*)" + SecretValue,
        Options | RegexOptions.ExplicitCapture);

    private static readonly Regex SecretTemplate = new(@"\b((Bearer|Basic)\s+|(authorization|" + SecretName + @")[""']?\s*[=:]\s*[""']?)\{", Options);

    private volatile KnownSecrets? _known;

    // This bounded pattern runs once per structured field on every log entry.
    [GeneratedRegex(@"^(?:x-)?(authorization|" + SecretName + @")\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretField();

    // A provider gets the arguments separately, even when the rendered message has been cleaned.
    public static bool IsSecretField(string key, object? value) =>
        key == "{OriginalFormat}" ? value is string template && SecretTemplate.IsMatch(template) : SecretField().IsMatch(key);

    public static string ExceptionMessage(Exception exception) => exception switch
    {
        // The message of PostgreSQL can repeat a stored value, and an aggregate repeats the messages of its causes.
        PostgresException postgres => DatabaseErrors.Describe(postgres),
        AggregateException => "several causes",
        _ => exception.Message,
    };

    public string Redact(string text) => Redact(text, LongestText);

    public string Describe(Exception exception)
    {
        if (exception is RedactedException known) return known.ToString();
        var text = new StringBuilder();
        Append(text, exception, 0);
        // A carriage return alone would overwrite the line in a terminal, where only whole line ends are indented.
        return Redact(text.ToString(), LongestDescription).ReplaceLineEndings("\n");
    }

    private static void Append(StringBuilder text, Exception exception, int depth)
    {
        if (depth > 0) text.Append("\nCaused by ");
        text.Append(exception.GetType().FullName).Append(": ");
        text.Append(ExceptionMessage(exception));
        if (exception.StackTrace is { } stack) text.Append('\n').Append(stack.AsSpan(0, Math.Min(stack.Length, LongestStack)));
        if (depth == MostCauses) return;
        if (exception is AggregateException several)
        {
            foreach (var cause in several.InnerExceptions.Take(3)) Append(text, cause, depth + 1);
        }
        else if (exception.InnerException is { } inner)
        {
            Append(text, inner, depth + 1);
        }
    }

    /// <summary>
    /// U+0000 cannot be stored, and one such text would make the statement for all others fail. Control characters and those that change the direction of the text can
    /// make a line look like another.
    /// </summary>
    public static string Clean(string text)
    {
        var first = FindUnwanted(text, 0);
        if (first < 0) return text;
        var clean = text.ToCharArray();
        for (var i = first; i >= 0; i = FindUnwanted(text, i + 1)) clean[i] = '\uFFFD';
        return new string(clean);
    }

    /// <summary>
    /// For a text of the database that staff read. The application wrote some of them itself, such as the step of a job, and some were stored by a version
    /// that let the password of an address through.
    /// </summary>
    public static string Show(string text) => Clean(text.Contains('@') ? UserInfo.Replace(text, "${scheme}" + Removed + "@") : text);

    private static int FindUnwanted(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            else if (char.IsSurrogate(c) || (char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
                return i;
        }

        return -1;
    }

    private string Redact(string text, int longest)
    {
        // Half a secret at the end would not be recognized. So more is searched than returned.
        if (text.Length > 2 * longest) text = text[..(2 * longest)];
        if (text.Length >= ShortestSecret)
        {
            foreach (var form in Known().Forms)
            {
                if (text.Contains(form, StringComparison.Ordinal)) text = text.Replace(form, Removed, StringComparison.Ordinal);
            }
        }

        // Most structured fields lack the literal characters required by these patterns.
        // Tokens need a dot (JWT), an underscore (webhook) or an initial B (Basic or Bearer).
        if (text.Contains("-----", StringComparison.Ordinal)) text = Blocks.Replace(text, Removed);
        if (text.Contains('@')) text = UserInfo.Replace(text, "${scheme}" + Removed + "@");
        if (text.AsSpan().ContainsAny('.', '_') || text.AsSpan().ContainsAny('B', 'b')) text = Tokens.Replace(text, Removed);
        if (text.AsSpan().ContainsAny(':', '=')) text = Named.Replace(text, "${name}${sign}" + Removed);
        if (text.Length > longest) text = text[..(longest - 1)] + "…";
        return Clean(text);
    }

    /// <summary>The configured secrets as they are now. A replaced one is known at once, and the old one no longer opens anything.</summary>
    private KnownSecrets Known()
    {
        var secrets = settings.Secrets;
        // The lists are the same objects until the configuration changes.
        if (_known is { } known && known.IsOf(secrets)) return known;
        var values = secrets.Select(secret => secret.Values).ToArray();
        var forms = values.SelectMany(list => list).SelectMany(Parts).Where(part => part.Length >= ShortestSecret).SelectMany(Forms).Distinct(StringComparer.Ordinal);
        // The longest first, because one secret can be a part of another.
        return _known = new KnownSecrets(values, [.. forms.OrderByDescending(form => form.Length)]);
    }

    /// <summary>The value, and the password in it when it is a connection string.</summary>
    private static IEnumerable<string> Parts(string value)
    {
        yield return value.Trim();
        if (!value.Contains('=', StringComparison.Ordinal)) yield break;
        var parts = new DbConnectionStringBuilder();
        try
        {
            parts.ConnectionString = value;
        }
        catch (ArgumentException)
        {
            yield break;
        }

        foreach (var name in new[] { "password", "pwd", "ssl password", "accountkey" })
        {
            if (parts.TryGetValue(name, out var part) && part is string text) yield return text;
        }
    }

    /// <summary>As it is, in an address, and in JSON.</summary>
    private static string[] Forms(string value) => [value, Uri.EscapeDataString(value), JavaScriptEncoder.Default.Encode(value)];

    private sealed record KnownSecrets(IReadOnlyList<string>[] Values, string[] Forms)
    {
        public bool IsOf(IReadOnlyList<Secret> secrets)
        {
            for (var i = 0; i < Values.Length; i++)
            {
                if (!ReferenceEquals(Values[i], secrets[i].Values)) return false;
            }

            return Values.Length == secrets.Count;
        }
    }
}

/// <summary>An exception for logs after redaction. The loggers of the host write its texts as they are.</summary>
internal sealed class RedactedException(string message, string description) : Exception(message)
{
    public override string ToString() => description;
}
