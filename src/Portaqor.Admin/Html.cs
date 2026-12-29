using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Portaqor.Scry;

namespace Portaqor.Admin;

/// <summary>
/// Finished HTML. Text from jobs, webhooks and people is never trusted, so there is only one way to make HTML: an interpolated string,
/// whose values are encoded unless they are <see cref="Html"/> themselves. A plain string does not compile.
/// </summary>
/// <remarks>Values stand between tags or in attributes with double quotes, never in a tag name, a script or a style.</remarks>
internal readonly struct Html
{
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    private readonly string? _text;

    private Html(string text) => _text = text;

    public static Html Of(Writer content) => new(content.ToString());

    public static Html Join<T>(IEnumerable<T> items, Func<T, Html> each)
    {
        var text = new StringBuilder();
        foreach (var item in items) text.Append(each(item)._text);
        return new Html(text.ToString());
    }

    /// <summary>The content when the condition is true, else nothing.</summary>
    public static Html If(bool condition, Func<Html> content) => condition ? content() : default;

    public override string ToString() => _text ?? "";

    /// <summary>Takes the parts of an interpolated string from the compiler.</summary>
    [InterpolatedStringHandler]
    public readonly ref struct Writer
    {
        private readonly StringBuilder _text;

        public Writer(int literalLength, int formattedCount) => _text = new StringBuilder(literalLength + (formattedCount * 16));

        public void AppendLiteral(string markup) => _text.Append(markup);

        public void AppendFormatted(Html html) => _text.Append(html._text);

        public void AppendFormatted(string? text)
        {
            // Whatever a job, a file name or another system wrote: it must not turn the text around it.
            if (!string.IsNullOrEmpty(text)) _text.Append(Encoder.Encode(Redactor.Clean(text)));
        }

        public void AppendFormatted(long number) => _text.Append(number.ToString("N0", CultureInfo.InvariantCulture));

        public void AppendFormatted(Guid id) => _text.Append(id.ToString("D"));

        public override string ToString() => _text.ToString();
    }
}
