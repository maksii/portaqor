using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Portaqor.Definitions;

namespace Portaqor.Scry;

/// <summary>
/// What staff may read about refused fields. The messages are written for the person who has just entered the values, and an application easily
/// repeats a value in them. Staff need the reason and not the value, so every value that somebody entered is taken out, also when the message writes a
/// number or a date in another way. The host log gets only the names of the fields, which are the <see cref="Exception.Message"/>.
/// </summary>
internal static partial class EnteredValues
{
    private const string Sign = "[entered value]";

    /// <summary>From this length on, the case makes no difference. A shorter one counts with the same letters only, and not when it reads like "no", a word of the message.</summary>
    private const int AnyCase = 3;

    /// <summary>One digit says nothing about a person, and is in many messages.</summary>
    private const int ShortestNumber = 2;

    private const int ShortestGrouped = 6;

    /// <summary>In all inputs. Whoever sends more and is refused leaves staff with the names of the fields.</summary>
    private const int MostValues = 5000;

    /// <summary>A message can round a number, or add zeros to it.</summary>
    private const int MostDecimals = 6;

    // A long or ambiguous message must not hold up the journal. Keep only the field names on timeout.
    private const int MatchMilliseconds = 250;

    /// <returns>
    /// <c>Refused fields: amount (Too high.).</c> with the messages, without the values in <paramref name="entered"/>. Only the names when nobody can say
    /// which values there are.
    /// </returns>
    /// <param name="error">The refusal.</param>
    /// <param name="entered">The bound inputs. Empty when none could be bound: then the messages are those of Portaqor, which never repeat a value.</param>
    public static string Explain(PortaqorException error, params object[] entered)
    {
        if (error.Fields is not { Count: > 0 } fields) return error.Message;
        if (entered.Length == 0) return Text(static message => message);
        try
        {
            var values = new Values(string.Join('\n', fields.SelectMany(field => field.Value)));
            foreach (var input in entered)
            {
                if (!values.Add(JsonSerializer.SerializeToElement(input, input.GetType(), PortaqorJson.Plain))) return error.Message;
            }
            return Text(values.Remove);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException or RegexMatchTimeoutException)
        {
            return error.Message;
        }

        string Text(Func<string, string> change) =>
            $"Refused fields: {string.Join(", ", fields.Select(field => $"{field.Key} ({change(string.Join(' ', field.Value))})"))}.";
    }

    /// <summary>Digits with what groups them or stands before the decimals: <c>1250.5</c>, <c>1,250.50</c>, <c>1.250,50</c>, <c>1 250,5</c> or <c>1'250.5</c>.</summary>
    [GeneratedRegex(@"(?<![\p{L}\p{Nd}])\p{Nd}+(?:[.,'’\u00A0\u202F ]\p{Nd}+)*(?![\p{L}\p{Nd}])", RegexOptions.CultureInvariant, MatchMilliseconds)]
    private static partial Regex Numbers();

    /// <summary>A date in digits in any order, or with the name of the month in any language. A time can follow.</summary>
    [GeneratedRegex(
        @"(?<!\p{Nd})(?:\p{Nd}{1,4}(?<s>[-./]\s?|\s)\p{Nd}{1,2}\k<s>\p{Nd}{1,4}|(?<name>\p{Nd}{1,2}(?:\.|st|nd|rd|th|º)?(?:\s\p{L}+\.?){1,3},?\s\p{Nd}{4}|\p{L}+\.?\s\p{Nd}{1,2}(?:st|nd|rd|th)?,?\s\p{Nd}{4}))(?!\p{Nd})"
        + @"(?:[T,]?\s?\p{Nd}{1,2}:\p{Nd}{2}(?::\p{Nd}{2}(?:[.,]\p{Nd}+)?)?(?:\s?[AaPp]\.?[Mm]\b\.?)?Z?)?",
        RegexOptions.CultureInvariant, MatchMilliseconds)]
    private static partial Regex Dates();

    [GeneratedRegex(@"\p{Nd}+", RegexOptions.CultureInvariant, MatchMilliseconds)]
    private static partial Regex Digits();

    /// <summary>The values that a text contains.</summary>
    private sealed class Values(string said)
    {
        private readonly HashSet<string> _texts = [with(StringComparer.OrdinalIgnoreCase)];
        private readonly HashSet<string> _short = [];
        private readonly HashSet<string> _numbers = [];
        private readonly HashSet<string> _grouped = [with(StringComparer.OrdinalIgnoreCase)];
        private readonly Lazy<string> _saidTogether = new(() => Together(said));
        private readonly HashSet<DateOnly> _dates = [];
        private readonly HashSet<string> _numbersSaid = [.. Numbers().Matches(said).SelectMany(match => match.Value.Split(' ').Append(match.Value)).Select(Plain)];
        private readonly bool _saysDates = Dates().IsMatch(said);
        private int _left = MostValues;

        /// <returns>False when there are too many to look at.</returns>
        public bool Add(JsonElement item)
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.Object:
                    return item.EnumerateObject().All(property => Add(property.Value));
                case JsonValueKind.Array:
                    return item.EnumerateArray().All(Add);
                case JsonValueKind.String:
                    AddText(item.GetString()!.Trim());
                    return --_left > 0;
                case JsonValueKind.Number:
                    AddNumber(item.GetRawText());
                    return --_left > 0;
                default:
                    return true;
            }
        }

        public string Remove(string message)
        {
            // Dates first, because the parts of one are numbers. Then the longest: one value can be a part of another one.
            if (_dates.Count > 0) message = Dates().Replace(message, match => IsEntered(match) ? Sign : match.Value);
            foreach (var (texts, options) in new[] { (_texts, RegexOptions.IgnoreCase), (_short, RegexOptions.None) })
            {
                if (texts.Count == 0) continue;
                message = Replace(texts, Regex.Escape, options);
            }

            if (_grouped.Count > 0) message = Replace(_grouped, text => string.Join(@"[\s-]?", text.Select(character => Regex.Escape(character.ToString()))), RegexOptions.IgnoreCase);

            return _numbers.Count == 0 ? message : Numbers().Replace(message, RemoveNumbers);

            string Replace(HashSet<string> texts, Func<string, string> pattern, RegexOptions options) => Regex.Replace(
                message,
                string.Join('|', texts.OrderByDescending(text => text.Length).Select(text => $"{Edge(text[0], "(?<!")}{pattern(text)}{Edge(text[^1], "(?!")}")),
                Sign,
                options | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(MatchMilliseconds));
        }

        private void AddText(string text)
        {
            if (text.Length == 0) return;
            if (text.Length >= AnyCase)
            {
                if (said.Contains(text, StringComparison.OrdinalIgnoreCase)) _texts.Add(text);
            }
            else if (said.Contains(text, StringComparison.Ordinal) && (text.Length > 1 ? !text.All(char.IsAsciiLetterLower) : !char.IsAscii(text[0])))
            {
                _short.Add(text);
            }

            AddDateOrNumber(text);

            // Such as an account or telephone number, which a message easily writes in other groups.
            if (text.Any(char.IsDigit) && Together(text) is { Length: >= ShortestGrouped } together && _saidTogether.Value.Contains(together, StringComparison.OrdinalIgnoreCase))
                _grouped.Add(together);
        }

        private void AddDateOrNumber(string text)
        {
            if (_saysDates && text.Length >= 10 && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            {
                // The day can be another one where the application is.
                foreach (var days in (int[])[-1, 0, 1])
                {
                    if ((days == 0 || text.Length > 10) && InRange(date, days)) _dates.Add(DateOnly.FromDateTime(date.DateTime).AddDays(days));
                }
            }
            else if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                AddNumber(text);
            }
        }

        private static bool InRange(DateTimeOffset date, int days) => days < 0 ? date.Year > 1 : days == 0 || date.Year < 9999;

        private void AddNumber(string raw)
        {
            if (_numbersSaid.Count == 0 || !decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return;
            number = Math.Abs(number);
            for (var decimals = 0; decimals <= MostDecimals; decimals++)
            {
                foreach (var rounding in (MidpointRounding[])[MidpointRounding.AwayFromZero, MidpointRounding.ToEven, MidpointRounding.ToZero])
                    AddSaid(Plain(Math.Round(number, decimals, rounding).ToString($"F{decimals}", CultureInfo.InvariantCulture)));
            }
        }

        private void AddSaid(string plain)
        {
            if (plain.Length >= ShortestNumber && _numbersSaid.Contains(plain)) _numbers.Add(plain);
        }

        private bool IsEntered(Match said)
        {
            int[] parts = [.. Digits().Matches(said.Value).Take(3).Select(part => int.Parse(Plain(part.Value), CultureInfo.InvariantCulture))];
            return _dates.Any(date => said.Groups["name"].Success
                ? parts[0] == date.Day && parts[1] == date.Year
                : parts.Order().SequenceEqual(new[] { date.Day, date.Month, parts.Any(part => part > 99) ? date.Year : date.Year % 100 }.Order()));
        }

        /// <summary>A space groups the digits of one number, and it separates two.</summary>
        private string RemoveNumbers(Match said) => _numbers.Contains(Plain(said.Value)) ? Sign
            : string.Join(' ', said.Value.Split(' ').Select(part => _numbers.Contains(Plain(part)) ? Sign : part));

        /// <summary>A whole word only. Not where a script writes words without a space between them, or joins them.</summary>
        private static string Edge(char edge, string look) =>
            CharUnicodeInfo.GetUnicodeCategory(edge) is UnicodeCategory.OtherLetter ? "" : $@"{look}[\p{{L}}\p{{Nd}}])";

        private static string Together(string text) => string.Concat(text.Where(character => character != '-' && !char.IsWhiteSpace(character)));

        /// <summary>Only the digits, as <c>0</c> to <c>9</c>.</summary>
        private static string Plain(string text)
        {
            var digits = new StringBuilder(text.Length);
            foreach (var character in text)
            {
                if (char.IsDigit(character)) digits.Append((int)char.GetNumericValue(character));
            }

            return digits.ToString();
        }
    }
}
