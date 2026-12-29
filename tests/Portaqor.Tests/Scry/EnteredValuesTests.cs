using System.Text.RegularExpressions;
using Portaqor.Scry;

namespace Portaqor.Tests.Scry;

public sealed class EnteredValuesTests
{
    private sealed record Order(string Name, decimal Amount, string[] Notes, string Section = "section", string? City = null, bool Express = true);

    private sealed class SlowInput(string value)
    {
        public string Name => throw new RegexMatchTimeoutException(value, "pattern", TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public void A_timeout_while_redacting_leaves_only_field_names()
    {
        var error = PortaqorException.InvalidField("name", "Ada Example is not recognised.");

        Assert.Equal("Refused fields: name.", EnteredValues.Explain(error, new SlowInput("Ada Example")));
    }

    [Theory]
    [InlineData("Too high.", "Too high.")]
    [InlineData("Ada Example is not known here.", "[entered value] is not known here.")]
    [InlineData("ADA EXAMPLE is not known here.", "[entered value] is not known here.")]
    [InlineData("1250.5 is more than 1000.", "[entered value] is more than 1000.")]
    [InlineData("Remove 'call me at night'.", "Remove '[entered value]'.")]
    // One value is a part of the other.
    [InlineData("Ada Example Ltd is a company.", "[entered value] is a company.")]
    // No whole word.
    [InlineData("Undertows are out.", "Undertows are out.")]
    // Another way to write the same number.
    [InlineData("1,250.50 is more than 1,000.", "[entered value] is more than 1,000.")]
    [InlineData("1.250,50 ist mehr als 1.000.", "[entered value] ist mehr als 1.000.")]
    [InlineData("1\u00A0250,5 € is too much, 1251 as well.", "[entered value] € is too much, [entered value] as well.")]
    [InlineData("Between 1250.5 and 2000, in 12 rates.", "Between [entered value] and 2000, in 12 rates.")]
    // A short text counts with the same letters only, and a word like "no" does not.
    [InlineData("There is no such row.", "There is no such row.")]
    [InlineData("Li is not known. li is a unit.", "[entered value] is not known. li is a unit.")]
    [InlineData("李雷不在名单上。", "[entered value]不在名单上。")]
    public void Staff_read_the_reason_without_the_values_that_somebody_entered(string message, string expected)
    {
        var input = new Order("Ada Example", 1250.5m, ["Ada Example Ltd", "call me at night", "tow", "no", "Li", "李雷"]);
        var error = PortaqorException.InvalidField("amount", message);

        Assert.Equal($"Refused fields: amount ({expected}).", EnteredValues.Explain(error, input));
        // This is what a log gets.
        Assert.Equal("Refused fields: amount.", error.Message);
    }

    [Fact]
    public void The_name_of_a_field_stays_when_a_value_reads_the_same()
    {
        var error = PortaqorException.InvalidFields(new Dictionary<string, string[]> { ["section"] = ["Unknown section.", "Choose one."], ["city"] = ["Enter a city."] });

        Assert.Equal("Refused fields: section (Unknown [entered value]. Choose one.), city (Enter a city.).", EnteredValues.Explain(error, new Order("Ada", 1, [])));
    }

    [Theory]
    [InlineData("1990-03-05 is too early.", "[entered value] is too early.")]
    [InlineData("05/03/1990 is before 01/01/2000.", "[entered value] is before 01/01/2000.")]
    [InlineData("3/5/90 is too early.", "[entered value] is too early.")]
    [InlineData("5. März 1990 liegt vor dem 1. Januar 2000.", "[entered value] liegt vor dem 1. Januar 2000.")]
    [InlineData("March 5, 1990 is too early.", "[entered value] is too early.")]
    [InlineData("5 de marzo de 1990 es demasiado pronto.", "[entered value] es demasiado pronto.")]
    [InlineData("On 24.12.2026 14:30 nobody is here.", "On [entered value] nobody is here.")]
    [InlineData("DE02 1203 0000 0000 2020 51 is closed.", "[entered value] is closed.")]
    [InlineData("Call +49 30 1234567 instead.", "Call +[entered value] instead.")]
    public void Dates_and_grouped_numbers_go_however_the_message_writes_them(string message, string expected)
    {
        var input = new { Born = new DateOnly(1990, 3, 5), At = new DateTimeOffset(2026, 12, 24, 13, 30, 0, TimeSpan.Zero), Account = "DE02120300000000202051", Phone = "0049-30-1234567", Short = "49301234567" };

        Assert.Equal($"Refused fields: born ({expected}).", EnteredValues.Explain(PortaqorException.InvalidField("born", message), input));
    }

    [Fact]
    public void Every_input_counts() => Assert.Equal(
        "Refused fields: iban ([entered value] is not the account of [entered value].).",
        EnteredValues.Explain(PortaqorException.InvalidField("iban", "DE123 is not the account of Ada."), new { Name = "Ada" }, new { Iban = "DE123" }));

    [Fact]
    public void Without_an_input_the_messages_are_those_of_the_check_itself() =>
        Assert.Equal("Refused fields: $ (Send an object.).", EnteredValues.Explain(PortaqorException.InvalidField("$", "Send an object.")));

    /// <summary>When nobody can tell the values, only the names are left.</summary>
    [Fact]
    public void An_input_that_cannot_be_looked_through_leaves_the_names()
    {
        var error = PortaqorException.InvalidField("rows", "Row 17 is Ada Example.");

        Assert.Equal("Refused fields: rows.", EnteredValues.Explain(error, new { Rows = Enumerable.Range(0, 6000).ToArray() }));
        Assert.Equal("Refused fields: rows.", EnteredValues.Explain(error, new { Work = typeof(string) }));
    }
}
