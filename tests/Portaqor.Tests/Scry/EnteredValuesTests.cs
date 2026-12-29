using Portaqor.Scry;

namespace Portaqor.Tests.Scry;

public sealed class EnteredValuesTests
{
    private sealed record Order(string Name, decimal Amount, string[] Notes, string Section = "section", string? City = null, bool Express = true);

    [Theory]
    [InlineData("Too high.", "Too high.")]
    [InlineData("Ada Example is not known here.", "[entered value] is not known here.")]
    [InlineData("ADA EXAMPLE is not known here.", "[entered value] is not known here.")]
    [InlineData("1250.5 is more than 1000.", "[entered value] is more than 1000.")]
    [InlineData("Remove 'call me at night'.", "Remove '[entered value]'.")]
    // One value is a part of the other.
    [InlineData("Ada Example Ltd is a company.", "[entered value] is a company.")]
    // No whole word, and too short to say anything.
    [InlineData("Undertows are out.", "Undertows are out.")]
    [InlineData("There is no such row.", "There is no such row.")]
    public void Staff_read_the_reason_without_the_values_that_somebody_entered(string message, string expected)
    {
        var input = new Order("Ada Example", 1250.5m, ["Ada Example Ltd", "call me at night", "tow", "no"]);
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

    [Fact]
    public void Without_an_input_the_messages_are_those_of_the_check_itself() =>
        Assert.Equal("Refused fields: $ (Send an object.).", EnteredValues.Explain(PortaqorException.InvalidField("$", "Send an object."), null));

    /// <summary>When nobody can tell the values, only the names are left.</summary>
    [Fact]
    public void An_input_that_cannot_be_looked_through_leaves_the_names()
    {
        var error = PortaqorException.InvalidField("rows", "Row 17 is Ada Example.");

        Assert.Equal("Refused fields: rows.", EnteredValues.Explain(error, new { Rows = Enumerable.Range(0, 6000).ToArray() }));
        Assert.Equal("Refused fields: rows.", EnteredValues.Explain(error, new { Work = typeof(string) }));
    }
}
