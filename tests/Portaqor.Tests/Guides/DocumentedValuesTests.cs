using System.Globalization;
using System.Text.RegularExpressions;
using Portaqor.Configuration;
using Portaqor.Pipeline;
using Portaqor.TestKit;

namespace Portaqor.Tests.Guides;

/// <summary>The defaults and status codes that the tables of the contract name are those of the code.</summary>
public sealed partial class DocumentedValuesTests
{
    private static string Contract() => File.ReadAllText(Repository.PathOf("docs", "contracts.md")).ReplaceLineEndings("\n");

    /// <summary>Key and default of every row of the configuration tables. A row can name several keys with several values.</summary>
    private static Dictionary<string, string> Defaults(string section)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in section.Split('\n').Where(line => line.StartsWith("| `", StringComparison.Ordinal)))
        {
            var cells = line.Split('|');
            var keys = Code().Matches(cells[1]).Select(match => match.Groups[1].Value).ToList();
            var values = cells[2].Split(',').Select(value => value.Trim().Trim('`')).ToList();
            if (keys.Count == values.Count)
                for (var i = 0; i < keys.Count; i++) rows[keys[i]] = values[i];
            else
                foreach (var key in keys) rows[key] = cells[2].Trim();
        }

        return rows;
    }

    private static string Part(string from, string to) => Contract().Split($"\n{from}\n")[1].Split($"\n{to}\n")[0];

    private static PortaqorSettings Load(params (string Key, string? Value)[] changes)
    {
        var model = TestModel.Create(changes: changes);
        Assert.Empty(model.Problems);
        return model.Settings;
    }

    [Fact]
    public void A_documented_default_written_out_changes_nothing()
    {
        var rows = Defaults(Part("### Database, limits and retention", "### Services"));
        // What has no value of its own: a required setting, or a default that depends on something else.
        var written = rows.Where(row => Value().IsMatch(row.Value)).ToList();
        Assert.True(written.Count > 35, $"Only {written.Count} defaults were read.");
        var usual = Load();

        Assert.All(written, row =>
        {
            var set = Load(($"Portaqor:{row.Key}", row.Value));
            Assert.True(
                usual.Limits == set.Limits && usual.Retention == set.Retention && usual.Workers == set.Workers && usual.Live == set.Live && usual.Files == set.Files
                    && usual.MaxDecisionAge == set.MaxDecisionAge && usual.MaxRecordAge == set.MaxRecordAge && usual.Paused == set.Paused && usual.Database.AutoUpgrade == set.Database.AutoUpgrade
                    && usual.Proxy.ForwardLimit == set.Proxy.ForwardLimit && usual.Startup == set.Startup
                    && usual.Diagnostics == set.Diagnostics && usual.HideDevelopmentHints == set.HideDevelopmentHints,
                $"contracts.md says that the default of {row.Key} is {row.Value}.");
        });
    }

    /// <summary>A new setting of these sections needs a row in the contract.</summary>
    [Theory]
    [InlineData("Limits", typeof(LimitSettings))]
    [InlineData("Retention", typeof(RetentionSettings))]
    [InlineData("Workers", typeof(WorkerSettings))]
    [InlineData("Live", typeof(LiveSettings))]
    [InlineData("Files", typeof(FileSettings))]
    [InlineData("Startup", typeof(StartupSettings))]
    [InlineData("Diagnostics", typeof(DiagnosticSettings))]
    public void Every_setting_has_a_row(string section, Type settings)
    {
        var rows = Defaults(Part("### Database, limits and retention", "### Services"));
        // Api and Worker are the two values of Workers:Roles.
        var names = settings.GetProperties().Select(property => property.Name).Where(name => name is not ("Api" or "Worker"));

        Assert.All(names, name => Assert.Contains($"{section}:{name}", rows.Keys));
    }

    [Fact]
    public void The_documented_defaults_of_services_callers_and_endpoints_are_those_of_the_code()
    {
        var services = Defaults(Part("### Services", "### Callers"));
        var callers = Defaults(Part("### Callers", "### Webhook endpoints"));
        var endpoints = Defaults(Part("### Webhook endpoints", "### Access paths"));
        var model = TestModel.Create(
            p =>
            {
                p.Service("erp", ServiceSignIn.None());
                p.Caller("shop", CallerSignIn.ApiKey("x-api-key")).Event<Paid>("paid").EventId(paid => paid.Id).Handle((_, _, _) => Task.CompletedTask);
                p.Webhook<Paid>("order.sent");
            },
            changes:
            [
                ("Portaqor:Services:erp:Url", "https://erp.example.com/"),
                ("Portaqor:Callers:shop:KeyHashes", "sha256:" + new string('0', 64)),
                ("Portaqor:WebhookEndpoints:warehouse:Url", "https://warehouse.example.com/"),
                ("Portaqor:WebhookEndpoints:warehouse:Types", "order.sent"),
                ("Portaqor:WebhookEndpoints:warehouse:Secrets", "whsec_" + new string('A', 32)),
            ]);
        Assert.Empty(model.Problems);
        var settings = model.Settings;
        var service = settings.Services["erp"];
        var caller = settings.Callers["shop"];

        Assert.Equal(Time(services["Timeout"]), service.Timeout);
        Assert.Equal(Number(services["MaxParallel"]), service.MaxParallel);
        Assert.Equal(Number(services["MaxResponseMb"]), service.MaxResponseMb);
        Assert.Equal(Number(services["MaxRetries"]), service.MaxRetries);
        Assert.Equal(bool.Parse(services["RefreshOnUnauthorized"]), service.RefreshOnUnauthorized);
        Assert.Equal(bool.Parse(services["LogCalls"]), service.LogCalls);
        Assert.Equal(Time(services["TokenTimeout"]), service.TokenTimeout);
        Assert.Null(service.TokenReuse);
        Assert.Equal(Number(callers["BodyKb"]), caller.BodyKb);
        Assert.Equal(Number(callers["PerMinute"]), caller.PerMinute);
        Assert.Equal(Time(callers["ReceiveTimeout"]), caller.ReceiveTimeout);
        Assert.Equal(Time(callers["SignatureWindow"]), caller.SignatureWindow);
        Assert.Equal(bool.Parse(callers["LogReceipts"]), caller.LogReceipts);
        var endpoint = settings.WebhookEndpoints["warehouse"];
        Assert.Equal(Time(endpoints["Timeout"]), endpoint.Timeout);
        Assert.Equal(Number(endpoints["Attempts"]), endpoint.Attempts);
        Assert.Equal(Time(endpoints["MaxAge"]), endpoint.MaxAge);
        Assert.Equal(Number(endpoints["PauseAfterFailures"]), endpoint.PauseAfterFailures);
        Assert.Equal(Time(endpoints["PauseAfter"]), endpoint.PauseAfter);
        Assert.Null(endpoint.RetryDelay);
    }

    [Fact]
    public void The_table_of_errors_has_every_code_with_its_status()
    {
        var documented = ErrorRow().Matches(Part("### Errors", "### Live stream")).Select(match => $"{match.Groups[1].Value} {match.Groups[2].Value}");
        var actual = Enum.GetValues<ErrorCode>().Select(code => ErrorCodes.Describe(code)).Select(described => $"{described.Status} {described.Code}");

        Assert.Equal(actual.Order(StringComparer.Ordinal), documented.Order(StringComparer.Ordinal));
    }

    private sealed record Paid(string Id);

    private static int Number(string text) => int.Parse(text, CultureInfo.InvariantCulture);

    private static TimeSpan Time(string text) => TimeSpan.ParseExact(text, "c", CultureInfo.InvariantCulture);

    [GeneratedRegex("`([A-Za-z:]+)`")]
    private static partial Regex Code();

    [GeneratedRegex(@"\A(true|false|[0-9]+|([0-9]+\.)?[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?)\z")]
    private static partial Regex Value();

    [GeneratedRegex(@"^\| (\d{3}) \| `([a-z_]+)` \|", RegexOptions.Multiline)]
    private static partial Regex ErrorRow();
}
