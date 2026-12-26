using Portaqor.Configuration;

namespace Portaqor.Tests;

public sealed class AccessPathSettingsTests
{
    private static readonly (string, string?)[] Path =
    [
        ("Portaqor:AccessPaths:region:Target", "smp_case"),
        ("Portaqor:AccessPaths:region:Steps:0:To", "smp_access"),
        ("Portaqor:AccessPaths:region:Steps:0:Via", "smp_contactid"),
        ("Portaqor:AccessPaths:region:Steps:0:Where:0", "statecode = 0"),
        ("Portaqor:AccessPaths:region:Steps:0:Where:1", "smp_until is null or smp_until > now"),
        ("Portaqor:AccessPaths:region:Steps:1:To", "smp_case"),
        ("Portaqor:AccessPaths:region:Steps:1:Via", "smp_accountid"),
        ("Portaqor:AccessPaths:region:Steps:1:IncludeDescendants", "true"),
        ("Portaqor:AccessPaths:region:Allows:0", "read"),
        ("Portaqor:AccessPaths:region:Allows:1", "appendTo"),
    ];

    [Fact]
    public void A_path_is_read_with_its_conditions()
    {
        var path = TestModel.Create(null, null, Path).Require().Registrations.AccessPaths["region"];

        Assert.Equal(("smp_case", Privilege.Read | Privilege.AppendTo), (path.Target, path.Allows));
        Assert.Equal(["statecode = 0", "smp_until is null or smp_until > now"], path.Steps[0].Where.Select(condition => condition.ToString()));
        Assert.True(path.Steps[1].IncludeDescendants);
    }

    [Theory]
    [InlineData("a = 1", typeof(decimal))]
    [InlineData("a = 'it''s'", typeof(string))]
    [InlineData("a = true", typeof(bool))]
    [InlineData("a = 10000000-0000-0000-0000-000000000001", typeof(Guid))]
    [InlineData("a >= 2027-01-31", typeof(DateTimeOffset))]
    [InlineData("a in [1, 2,3]", typeof(decimal))]
    public void Values_have_a_type(string text, Type type) =>
        Assert.All(PathConditionParser.Parse(text).Alternatives.Single().Values, value => Assert.IsType(type, value));

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("a =")]
    [InlineData("a <> 1")]
    [InlineData("a != 1")]
    [InlineData("a not in [1]")]
    [InlineData("a = active")]
    [InlineData("a = 'open")]
    [InlineData("a in []")]
    [InlineData("a in [1")]
    [InlineData("a = 1 and b = 2")]
    [InlineData("a = 1 or b = 2")]
    [InlineData("a = 1 or")]
    [InlineData("a is not 1")]
    [InlineData("a > 'x'")]
    [InlineData("a.b = 1")]
    [InlineData("a = 1; drop")]
    [InlineData("A = 1")]
    public void Anything_else_is_refused(string text) => Assert.Throws<FormatException>(() => PathConditionParser.Parse(text));

    [Fact]
    public void Mistakes_name_the_step()
    {
        var problems = TestModel.Create(null, null,
        [
            .. Path,
            ("Portaqor:AccessPaths:region:Steps:0:Where:0", "statecode <> 0"),
            ("Portaqor:AccessPaths:region:Steps:0:From", "contact"),
            ("Portaqor:AccessPaths:region:Steps:1:From", "contact"),
            ("Portaqor:AccessPaths:region:Steps:1:To", "account"),
            ("Portaqor:AccessPaths:region:Allows:0", "all"),
        ]).Problems;

        Assert.Equal(4, problems.Count);
        Assert.Contains("Portaqor:AccessPaths:region:Steps:1:From must be 'smp_access', the table that the path has reached.", problems);
        Assert.Contains(problems, problem => problem.StartsWith("Portaqor:AccessPaths:region:Steps:0:Where 'statecode <> 0'", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("Portaqor:AccessPaths:region:Steps must end at", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("Portaqor:AccessPaths:region:Allows has 'all'", StringComparison.Ordinal));
    }
}
