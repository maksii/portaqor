using System.Text.Json;
using System.Text.RegularExpressions;
using Portaqor.Definitions;

namespace Portaqor.Scry;

/// <summary>
/// What staff may read about refused fields. The messages are written for the person who has just entered the values, and an application easily
/// repeats a value in them. Staff need the reason and not the value, so every value of the input is taken out. The host log gets only the names of
/// the fields, which are the <see cref="Exception.Message"/>.
/// </summary>
internal static class EnteredValues
{
    private const string Sign = "[entered value]";

    /// <summary>A shorter text is a word like "no" more often than something about a person.</summary>
    private const int ShortestText = 3;

    private const int ShortestNumber = 2;

    /// <summary>Of an input. Whoever sends more and is refused leaves staff with the names of the fields.</summary>
    private const int MostValues = 5000;

    /// <returns>
    /// <c>Refused fields: amount (Too high.).</c> with the messages, without the values in <paramref name="input"/>. Only the names when nobody can say
    /// which values there are.
    /// </returns>
    /// <param name="error">The refusal.</param>
    /// <param name="input">The bound input. Null when it could not be bound: then the messages are those of Portaqor, which never repeat a value.</param>
    public static string Explain(PortaqorException error, object? input)
    {
        if (error.Fields is not { Count: > 0 } fields) return error.Message;
        if (input is null) return Text(static message => message);
        var said = string.Join('\n', fields.SelectMany(field => field.Value));
        var values = new List<string>();
        try
        {
            if (!Collect(JsonSerializer.SerializeToElement(input, input.GetType(), PortaqorJson.Plain), said, values)) return error.Message;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return error.Message;
        }

        if (values.Count == 0) return Text(static message => message);
        // The longest first: one value can be a part of another one.
        var longestFirst = values.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(value => value.Length).Select(Regex.Escape);
        var any = new Regex($@"(?<![\p{{L}}\p{{Nd}}])(?:{string.Join('|', longestFirst)})(?![\p{{L}}\p{{Nd}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return Text(message => any.Replace(message, Sign));

        string Text(Func<string, string> change) =>
            $"Refused fields: {string.Join(", ", fields.Select(field => $"{field.Key} ({change(string.Join(' ', field.Value))})"))}.";
    }

    /// <summary>The values that the text contains.</summary>
    /// <returns>False when there are too many to look at.</returns>
    private static bool Collect(JsonElement element, string text, List<string> found)
    {
        var left = MostValues;
        return Visit(element);

        bool Visit(JsonElement item) => item.ValueKind switch
        {
            JsonValueKind.Object => item.EnumerateObject().All(property => Visit(property.Value)),
            JsonValueKind.Array => item.EnumerateArray().All(Visit),
            JsonValueKind.String => Add(item.GetString()!.Trim(), ShortestText),
            JsonValueKind.Number => Add(item.GetRawText(), ShortestNumber),
            _ => true,
        };

        bool Add(string value, int shortest)
        {
            if (value.Length >= shortest && text.Contains(value, StringComparison.OrdinalIgnoreCase)) found.Add(value);
            return --left > 0;
        }
    }
}
