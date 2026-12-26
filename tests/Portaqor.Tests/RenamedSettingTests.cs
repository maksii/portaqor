using Microsoft.Extensions.Configuration;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.TestKit;
using Xunit;

namespace Portaqor.Tests;

/// <summary>A renamed setting works for one more version, with a warning. Nothing has been renamed yet, so the names here are invented.</summary>
public sealed class RenamedSettingTests
{
    private static readonly RenamedSetting[] Renamed =
    [
        new("Portaqor:Site", "AppId", "ClientId"),
        new("Portaqor:Site", "Keys", "PublicKeys"),
        new("Portaqor:Services:*", "Password", "Key"),
    ];

    [Fact]
    public void An_old_name_still_works_and_is_warned_about()
    {
        var values = TestModel.Short();
        Rename(values, "Portaqor:Site:ClientId", "Portaqor:Site:AppId");
        values["Portaqor:Services:erp:Url"] = "https://erp.example.com";
        values["Portaqor:Services:erp:Password"] = "invented";
        var keys = values.Keys.Where(key => key.StartsWith("Portaqor:Site:PublicKeys", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var key in keys) Rename(values, key, key.Replace("PublicKeys", "Keys", StringComparison.Ordinal));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var problems = new List<string>();
        var settings = SettingsLoader.Load(configuration, problems, Renamed);

        Assert.Empty(problems);
        Assert.Equal(TestModel.Short()["Portaqor:Site:ClientId"], settings.Sites[0].ClientId);
        Assert.NotEmpty(settings.Sites[0].PublicKeys);
        Assert.Equal(
            [
                "Portaqor:Services:erp:Password is now called Portaqor:Services:erp:Key. The old name works until the next version.",
                "Portaqor:Site:AppId is now called Portaqor:Site:ClientId. The old name works until the next version.",
                "Portaqor:Site:Keys is now called Portaqor:Site:PublicKeys. The old name works until the next version.",
            ],
            settings.Warnings);
        Assert.Equal(["invented"], settings.Services["erp"].Key.Values);
        // A secret is read again where it is written, so it can still be replaced while the service runs.
        configuration["Portaqor:Services:erp:Password"] = "another";
        configuration.Reload();
        Assert.Equal(["another"], settings.Services["erp"].Key.Values);
    }

    [Fact]
    public void Both_names_at_once_are_an_error()
    {
        var values = TestModel.Short();
        values["Portaqor:Site:AppId"] = "another";

        var problems = new List<string>();
        var settings = SettingsLoader.Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), problems, Renamed);

        Assert.Equal(["Portaqor:Site:AppId is the old name of Portaqor:Site:ClientId. Use only Portaqor:Site:ClientId."], problems.Distinct());
        Assert.Empty(settings.Warnings);
    }

    [Fact]
    public void Without_a_rename_the_old_name_is_not_a_setting()
    {
        var values = TestModel.Short();
        values["Portaqor:Site:AppId"] = "another";

        var problems = new List<string>();
        SettingsLoader.Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), problems);

        Assert.Equal(["Portaqor:Site:AppId is not a known setting."], problems);
    }

    [Fact]
    public async Task The_start_and_the_command_check_say_which_old_names_are_in_use()
    {
        var settings = SettingsLoader.Load(new ConfigurationBuilder().AddInMemoryCollection(TestModel.Short()).Build(), []) with { Warnings = ["An old name."] };
        var report = new StartupReport();

        await new SettingsCheck(settings).CheckAsync(report, TestContext.Current.CancellationToken);

        Assert.Equal(["An old name."], report.Warnings);
    }

    private static void Rename(Dictionary<string, string?> values, string from, string to)
    {
        values[to] = values[from];
        values.Remove(from);
    }
}
