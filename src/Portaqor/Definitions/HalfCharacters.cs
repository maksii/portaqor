using System.Text.Json;

namespace Portaqor.Definitions;

/// <summary>
/// JSON can write half of a surrogate pair as an escape. It parses, but whatever then takes the text of that name or value gets an
/// <see cref="InvalidOperationException"/>.
/// </summary>
internal static class HalfCharacters
{
    /// <summary>True when a name or a value has one. False for a text that is not JSON.</summary>
    public static bool Contain(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String && reader.ValueIsEscaped) reader.GetString();
            }
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }
}
