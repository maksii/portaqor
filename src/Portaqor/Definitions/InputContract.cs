using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

using Portaqor.Pipeline;

namespace Portaqor.Definitions;

/// <summary>
/// A type that arrives as JSON: the input of an operation, job or wait, or the body of an event. Built once at startup, safe for
/// concurrent use.
/// </summary>
internal sealed class InputContract
{
    private readonly JsonTypeInfo _strict;
    private readonly JsonTypeInfo _lenient;
    private readonly InputValidator _validator;

    /// <summary>Throws when System.Text.Json cannot read the type, or when it contains a type that <see cref="Problems"/> names.</summary>
    public InputContract(Type type)
    {
        Type = type;
        _strict = PortaqorJson.Strict.GetTypeInfo(type);
        _lenient = PortaqorJson.Lenient.GetTypeInfo(type);
        if (Problems(_strict).FirstOrDefault() is { } problem) throw new NotSupportedException(problem);
        _validator = new InputValidator(_strict);
    }

    public Type Type { get; }

    /// <summary>The caller can name a row somewhere in this input.</summary>
    public bool HasId => _validator.HasId;

    /// <summary>
    /// Reads and validates the body of a page call. Every refusal is a <see cref="PortaqorException"/> with
    /// <see cref="ErrorCode.Invalid"/> that names the fields.
    /// </summary>
    public object Read(ReadOnlyMemory<byte> utf8, IServiceProvider services) => Read(utf8, _strict, services);

    /// <summary>The same for the body of an event and for stored input: unknown fields are ignored.</summary>
    public object ReadLenient(ReadOnlyMemory<byte> utf8, IServiceProvider services) => Read(utf8, _lenient, services);

    /// <summary>Validates a value that a handler made, for example the input of a job it starts.</summary>
    public void Validate(object input, IServiceProvider services)
    {
        if (!Type.IsInstanceOfType(input)) throw new InvalidOperationException($"Expected {Type.Name}, got {input.GetType().Name}.");
        _validator.Validate(input, services);
    }

    /// <summary>The form in which a value is stored and later read with <see cref="ReadLenient"/>.</summary>
    public byte[] Write(object input) => NullCharacters.Replace(JsonSerializer.SerializeToUtf8Bytes(input, _lenient));

    /// <summary>
    /// SHA-256 of the content. Field order, spaces and escapes of the request do not count, because the bound value is written
    /// again with sorted names.
    /// </summary>
    public byte[] Hash(object input) => Hash(input, null);

    /// <summary>
    /// The same for a page of a list: every page has the same hash. Top-level fields with exactly the value of <paramref name="token"/> do not
    /// count, and neither do those without a value, because the first page has no token.
    /// </summary>
    public byte[] HashForPage(object input, string? token) =>
        Hash(input, value => value.ValueKind is JsonValueKind.Null || (token is not null && value.ValueKind is JsonValueKind.String && value.ValueEquals(token)));

    private byte[] Hash(object input, Func<JsonElement, bool>? isLeftOut)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) WriteSorted(writer, JsonSerializer.SerializeToElement(input, _lenient), isLeftOut);
        return SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    private object Read(ReadOnlyMemory<byte> utf8, JsonTypeInfo type, IServiceProvider services)
    {
        object? value;
        try
        {
            value = JsonSerializer.Deserialize(utf8.Span, type);
        }
        catch (JsonException exception)
        {
            throw PortaqorException.InvalidFields(Explain(utf8, exception));
        }
        catch (InvalidOperationException) when (HalfCharacters.Contain(utf8.Span))
        {
            // The name of a dictionary entry, for example.
            throw PortaqorException.InvalidField("$", "A name or text has half a character.");
        }

        if (value is null) throw PortaqorException.InvalidField("$", "Send an object.");
        if (NullCharacters.Contain(utf8.Span)) throw PortaqorException.InvalidField("$", "The character U+0000 is not allowed.");
        _validator.Validate(value, services);
        return value;
    }

    /// <summary>Finds the names behind a parser error. The parser's own text names .NET types, so it is not shown.</summary>
    private Dictionary<string, string[]> Explain(ReadOnlyMemory<byte> utf8, JsonException exception)
    {
        // The path holds the names that the sender chose, of any length.
        var path = exception.Path is { Length: > 1 } full ? ErrorMapper.Cut(full[(full[1] == '.' ? 2 : 1)..], LongestName) : "$";
        try
        {
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 32 });
            // A missing field points to its containing object. Other rows of a large list can have
            // thousands of missing fields of their own, none of which belong to this error.
            var missing = new Dictionary<string, string[]>(StringComparer.Ordinal);
            FindMissing(document.RootElement, _strict, "", path == "$" ? "" : path, missing);
            if (missing.Count > 0) return missing;
        }
        catch (Exception unreadable) when (unreadable is JsonException or InvalidOperationException)
        {
            // Not JSON at all, or a name with half a character: the path of the first error is the best answer.
        }

        return new Dictionary<string, string[]> { [path] = ["This field is unknown, repeated or has a wrong value."] };
    }

    private static void FindMissing(JsonElement element, JsonTypeInfo? type, string path, string target, Dictionary<string, string[]> missing)
    {
        if (type is null || element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) || !target.StartsWith(path, StringComparison.Ordinal)) return;
        if (path == target)
        {
            if (type.Kind is JsonTypeInfoKind.Object && element.ValueKind is JsonValueKind.Object)
            {
                foreach (var property in type.Properties)
                {
                    if (property.IsRequired && !element.TryGetProperty(property.Name, out _)) missing[Join(path, property.Name)] = ["This field is required."];
                }
            }

            return;
        }

        switch (type.Kind)
        {
            case JsonTypeInfoKind.Object when element.ValueKind is JsonValueKind.Object:
                foreach (var property in type.Properties)
                {
                    if (element.TryGetProperty(property.Name, out var child)) FindMissing(child, type.Options.GetTypeInfo(property.PropertyType), Join(path, property.Name), target, missing);
                }

                break;
            case JsonTypeInfoKind.Enumerable when element.ValueKind is JsonValueKind.Array:
                // Follow only the index named by the parser, including at the root of the input.
                var rest = target.AsSpan(path.Length);
                var end = rest.IndexOf(']');
                if (rest[0] == '[' && end > 1
                    && int.TryParse(rest[1..end], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    && index < element.GetArrayLength())
                {
                    FindMissing(element[index], Element(type), target[..(path.Length + end + 1)], target, missing);
                }

                break;
            case JsonTypeInfoKind.Dictionary when element.ValueKind is JsonValueKind.Object:
                foreach (var entry in element.EnumerateObject()) FindMissing(entry.Value, Element(type), Join(path, entry.Name), target, missing);
                break;
        }
    }

    /// <summary>The longest name of a field, or path of fields, that an answer repeats.</summary>
    internal const int LongestName = 200;

    /// <summary>A name can be a key of a dictionary, which the sender chose, so it is cut here already.</summary>
    internal static string Join(string path, string name) => path.Length == 0 ? ErrorMapper.Cut(name, LongestName) : $"{path}.{ErrorMapper.Cut(name, LongestName)}";

    internal static JsonTypeInfo? Element(JsonTypeInfo type) => type.ElementType is { } element ? type.Options.GetTypeInfo(element) : null;

    /// <summary>
    /// Types whose content nobody declares. They would bypass validation, and a repeated name inside them throws something other
    /// than a parser error.
    /// </summary>
    private static IEnumerable<string> Problems(JsonTypeInfo root)
    {
        var seen = new HashSet<Type>();
        var open = new Stack<(JsonTypeInfo Type, string Path)>([(root, "")]);
        while (open.TryPop(out var next))
        {
            var (type, path) = next;
            if (!seen.Add(type.Type)) continue;
            var where = path.Length == 0 ? type.Type.Name : $"{root.Type.Name}.{path}";
            if (type.Type == typeof(object) || type.Type == typeof(JsonElement) || type.Type == typeof(JsonDocument) || type.Type.IsAssignableTo(typeof(JsonNode)))
                yield return $"{where} has the type {type.Type.Name}. Input must declare its fields.";
            foreach (var property in type.Properties)
            {
                if (property.IsExtensionData) yield return $"{where} collects unknown fields in '{property.Name}'. Input must declare its fields.";
                else open.Push((type.Options.GetTypeInfo(property.PropertyType), Join(path, property.Name)));
            }

            if (Element(type) is { } element) open.Push((element, path));
        }
    }

    private static void WriteSorted(Utf8JsonWriter writer, JsonElement element, Func<JsonElement, bool>? isLeftOut)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    if (isLeftOut?.Invoke(property.Value) == true) continue;
                    writer.WritePropertyName(property.Name);
                    WriteSorted(writer, property.Value, null);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteSorted(writer, item, null);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
