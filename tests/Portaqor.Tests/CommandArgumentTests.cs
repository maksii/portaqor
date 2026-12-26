using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Tests;

public sealed class CommandArgumentTests
{
    private static readonly SiteRegistry Two = TestModel.Create(null, TestModel.Named()).Require().Sites;
    private static readonly SiteRegistry One = TestModel.Create().Require().Sites;

    [Fact]
    public void Options_stand_anywhere_between_the_values()
    {
        var arguments = new CommandArguments(["detail", "--hours", "2", "contact", "--dataverse-environment", "main", "x"], "--hours", CommandArguments.Environment);

        Assert.Equal(["detail", "contact", "x"], arguments.Values);
        Assert.Equal(("2", "main"), (arguments["--hours"], arguments.RequireEnvironment(Two)));
    }

    [Theory]
    [InlineData("--force is not an option of this command.", "--force", "x")]
    [InlineData("--hours needs one value.", "x", "--hours")]
    [InlineData("--hours needs one value.", "--hours", "1", "--hours", "2")]
    public void A_wrong_option_is_never_ignored(string message, params string[] arguments) =>
        Assert.Equal(message, Assert.Throws<CommandUsageException>(() => new CommandArguments(arguments, "--hours")).Message);

    [Fact]
    public void An_environment_is_guessed_only_when_there_is_one()
    {
        Assert.Equal(One.Environments[0].Name, new CommandArguments([]).RequireEnvironment(One));
        Assert.StartsWith("Name the environment with --dataverse-environment.", Refusal(), StringComparison.Ordinal);
        Assert.StartsWith("There is no environment 'mian'. Known are: ", Refusal("--dataverse-environment", "mian"), StringComparison.Ordinal);

        static string Refusal(params string[] arguments) =>
            Assert.Throws<CommandUsageException>(() => new CommandArguments(arguments, CommandArguments.Environment).RequireEnvironment(Two)).Message;
    }
}
