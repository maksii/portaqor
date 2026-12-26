using System.Text.RegularExpressions;

namespace Portaqor;

/// <summary>The fixed forms of all names. Because "/" cannot appear, it is a safe separator in topics and hints.</summary>
internal static partial class Names
{
    public const string RegistrationForm = "1 to 63 lower-case letters, digits, '.' or '-', starting with a letter or digit";

    public const string ColumnForm = "lower-case letters, digits and '_', starting with a letter";

    /// <summary>Environments, sites and everything that is registered.</summary>
    public static bool IsRegistration(string? name) => name is not null && Registration().IsMatch(name);

    /// <summary>Tables, columns and relationships declared by a consumer, and keys of written values.</summary>
    public static bool IsColumn(string? name) => name is not null && Column().IsMatch(name);

    /// <summary>Relationships have schema names, which can contain capitals.</summary>
    public static bool IsRelationship(string? name) => name is not null && Relationship().IsMatch(name);

    public static bool IsScopeKey(string? key) => key is not null && Scope().IsMatch(key);

    /// <summary>A field of additional information.</summary>
    public static bool IsField(string? name) => name is not null && Field().IsMatch(name);

    /// <summary>An HTTP header.</summary>
    public static bool IsHeader(string? name) => name is not null && Header().IsMatch(name);

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.-]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Registration();

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Column();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,199}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Relationship();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Scope();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Field();

    [GeneratedRegex(@"\A[A-Za-z0-9!#$%&'*+.^_`|~-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Header();
}
