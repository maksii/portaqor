using Portaqor.Calls;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.Storage;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.TestKit;
using static Portaqor.IntegrationTests.PageCalls.CaseWorld;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>A plug-in of Dataverse refuses a change: a business rule says no, and nothing is broken.</summary>
public sealed class PluginRefusalTests(PostgresFixture postgres)
{
    private const string Said = "MARKED Closed cases stay as they are.";
    private const string Secret = "synthetic-dataverse-credential";
    private readonly CaseWorld _cases = new();

    private static void Register(PortaqorBuilder p)
    {
        CrashHost.Registrations.Add(p);
        p.Operation<CrashHost.Note, None>("case.caught").OnRecord("smp_case", input => input.Id, Privilege.Read | Privilege.Write).Allow(Rule.Baseline()).Writes("smp_note")
            .Handle(async (context, input, cancellationToken) =>
            {
                try
                {
                    await context.Record.UpdateAsync(new { smp_note = input.Text }, cancellationToken);
                }
                catch (PortaqorException refusal) when (refusal.PlugInMessage is { } said && said.Contains("Closed cases", StringComparison.Ordinal))
                {
                    throw PortaqorException.InvalidField("text", "This case takes no note any more.");
                }

                return None.Value;
            });
        p.Operation<CrashHost.Note, None>("case.audited.note").OnRecord("smp_case", input => input.Id, Privilege.Read | Privilege.Write).Allow(Rule.Baseline()).Writes("smp_note")
            .RequireAudit().Handle(async (context, input, cancellationToken) =>
            {
                await context.Record.UpdateAsync(new { smp_note = input.Text }, cancellationToken);
                return None.Value;
            });
        p.Job<CrashHost.Note, None>("case.later").OnRecord("smp_case", input => input.Id, Privilege.Read | Privilege.Write).Allow(Rule.Baseline()).Writes("smp_note").StartableByPages()
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.Record.UpdateAsync(new { smp_note = input.Text }, cancellationToken);
                return None.Value;
            });
    }

    private Task<Product> StartAsync() => Product.StartAsync(postgres, Register, new ProductOptions { Prepare = _cases.Prepare });

    private static void Refuse(Product product, int status = 400, string number = "0x80040265") =>
        product.Dataverse.Faults.Add(Fault.Error(status, number, $"{Said} Authorization: Bearer {Secret}"), request => request is { Table: "smp_case", Method: "PATCH" });

    private static async Task<string> StoredAsync(Product product)
    {
        var stored = new StringBuilder();
        await using var source = NpgsqlDataSource.Create(product.Database);
        await using var command = source.CreateCommand(
            "SELECT query_to_xml(format('SELECT * FROM %I.%I', schemaname, tablename), true, false, '')::text FROM pg_tables WHERE schemaname = 'portaqor'");
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken)) stored.AppendLine(reader.GetString(0));
        return stored.ToString();
    }

    private static Task<PageAnswer> StartJobAsync(Product product) =>
        new PageCall(product.Url, product.Site.Name, product.Site.Portal.Url, product.Site.Portal.Token(Ada), "jobs/case.later", new CrashHost.Note(Case, "x"))
            { Key = PageWorld.NewKey() }.SendAsync();

    /// <summary>The page shows it beside the field. Staff need the reason, and the log goes to systems that more people read.</summary>
    [Fact]
    public async Task A_message_that_repeats_what_somebody_entered_reaches_neither_staff_nor_the_log()
    {
        await using var product = await Product.StartAsync(
            postgres, p => p.Operation<CrashHost.Note, None>("case.named").OnRecord("smp_case", input => input.Id, Privilege.Read).Allow(Rule.Baseline()).ReadOnly()
                .Handle((_, input, _) => throw PortaqorException.InvalidField("text", $"{input.Text} is not on the list.")),
            new ProductOptions { Prepare = _cases.Prepare });
        using var database = new TestDatabase(product.Database);

        var answer = await RunAsync(product.Site, product.Url, new CrashHost.Note(Case, "Entered Person"), PageWorld.NewKey(), "case.named");

        Assert.Equal("400 invalid", answer.Outcome);
        Assert.Contains("Entered Person is not on the list.", answer.Text, StringComparison.Ordinal);
        await Eventually.PassesAsync(async () => Assert.Equal("Refused fields: text ([entered value] is not on the list.).", (string?)await database.ScalarAsync(
            "SELECT reason FROM portaqor.request_problem WHERE reference = $1", new NpgsqlParameter { Value = answer.Reference })));
        Assert.Contains("Refused fields: text.", product.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("not on the list", product.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Entered Person", product.Logs + await StoredAsync(product), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_the_plugin_said_is_only_in_detailed_logs()
    {
        await using var product = await StartAsync();
        using var database = new TestDatabase(product.Database);
        var tags = new ConcurrentQueue<string>();
        using var meter = new MeterListener { InstrumentPublished = (instrument, listener) => listener.EnableMeasurementEvents(instrument) };
        meter.SetMeasurementEventCallback<double>((_, _, measured, _) => Keep(measured));
        meter.SetMeasurementEventCallback<long>((_, _, measured, _) => Keep(measured));
        meter.Start();
        Refuse(product);

        var answer = await RunAsync(product.Site, product.Url, new CrashHost.Note(Case, "x"), PageWorld.NewKey(), "case.audited.note");
        var job = await StartJobAsync(product);

        Assert.Equal("400 invalid", answer.Outcome);
        Assert.DoesNotContain("MARKED", answer.Text + job.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, answer.Text + job.Text, StringComparison.Ordinal);
        await Eventually.PassesAsync(async () => Assert.Equal("failed", await database.ScalarAsync("SELECT state FROM portaqor.job")));
        await Eventually.PassesAsync(async () => Assert.Contains("switch on detailed logging", (string?)await database.ScalarAsync(
            "SELECT reason FROM portaqor.request_problem WHERE reference = $1", new NpgsqlParameter { Value = answer.Reference }) ?? "", StringComparison.Ordinal));
        // The log, and everything that is stored: audit, the rows behind the staff page, jobs and their timeline.
        Assert.Contains("0x80040265", product.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("MARKED", product.Logs.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("MARKED", await StoredAsync(product), StringComparison.Ordinal);
        Assert.NotEmpty(tags);
        Assert.DoesNotContain(tags, tag => tag.Contains("MARKED", StringComparison.Ordinal));

        // Staff switch it on and the person tries again.
        var unit = product.Services.GetRequiredService<WorkUnits>().Begin();
        product.Services.GetRequiredService<ILogSwitches>().Add(
            unit, new LogSwitch(Guid.CreateVersion7(), LogSwitchKind.Operation, "case.audited.note", null, "test", TimeSpan.FromMinutes(5)));
        await unit.CommitAsync(TestContext.Current.CancellationToken);
        var detailedReference = "";
        await Eventually.PassesAsync(async () =>
        {
            var again = await RunAsync(product.Site, product.Url, new CrashHost.Note(Case, "y"), PageWorld.NewKey(), "case.audited.note");
            Assert.Equal("400 invalid", again.Outcome);
            Assert.DoesNotContain("MARKED", again.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, again.Text, StringComparison.Ordinal);
            Assert.Contains(product.Logs.Entries, entry => entry.Contains(Said, StringComparison.Ordinal) && entry.Contains(again.Reference, StringComparison.Ordinal));
            detailedReference = again.Reference;
        });

        // The staff journal flushes in the background. Wait for the same call's completion before looking for leaks.
        await Eventually.TrueAsync(async () => await database.ScalarAsync(
            "SELECT EXISTS (SELECT 1 FROM portaqor.log_entry WHERE reference = $1 AND message LIKE '%ended:%0x80040265%')",
            new NpgsqlParameter { Value = detailedReference }) is true);
        var stored = await StoredAsync(product);
        Assert.DoesNotContain("MARKED", stored, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, stored + product.Logs, StringComparison.Ordinal);
        Assert.DoesNotContain(tags, tag => tag.Contains("MARKED", StringComparison.Ordinal) || tag.Contains(Secret, StringComparison.Ordinal));

        void Keep(ReadOnlySpan<KeyValuePair<string, object?>> measured)
        {
            foreach (var tag in measured) tags.Enqueue($"{tag.Key}={tag.Value}");
        }
    }

    [Fact]
    public async Task Detailed_job_errors_reach_only_the_host_and_omit_credentials()
    {
        await using var product = await StartAsync();
        using var database = new TestDatabase(product.Database);
        Refuse(product);

        Assert.Equal(0, (await product.RunAsync("log", "detail", "job", "case.later")).Code);
        await product.Services.GetRequiredService<LogSwitches>().ReadAsync(database.Database, TestContext.Current.CancellationToken);

        var page = await RunAsync(product.Site, product.Url, new CrashHost.Note(Case, "x"), PageWorld.NewKey(), "case.audited.note");
        Assert.Equal("400 invalid", page.Outcome);
        Assert.DoesNotContain("MARKED", product.Logs.ToString(), StringComparison.Ordinal);

        var job = await StartJobAsync(product);
        Assert.True(job.Status is 200 or 202, job.Text);
        await Eventually.TrueAsync(async () => await database.ScalarAsync(
            "SELECT EXISTS (SELECT 1 FROM portaqor.log_entry WHERE job_id IS NOT NULL AND message LIKE '%ended:%0x80040265%')") is true);
        Assert.Contains(Said, product.Logs.ToString(), StringComparison.Ordinal);
        var stored = await StoredAsync(product);
        Assert.DoesNotContain("MARKED", page.Text + job.Text + stored, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, page.Text + job.Text + stored + product.Logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_handler_catches_it_and_answers_in_its_own_words()
    {
        await using var product = await StartAsync();
        Refuse(product);

        var answer = await RunAsync(product.Site, product.Url, new CrashHost.Note(Case, "x"), PageWorld.NewKey(), "case.caught");

        Assert.Equal("400 invalid", answer.Outcome);
        Assert.Contains("This case takes no note any more.", answer.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("MARKED", answer.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(400, "0x80040265")]
    [InlineData(500, "0x80040265")]
    [InlineData(500, "0x80040224")]
    public async Task A_job_fails_at_once_and_does_not_try_again(int status, string number)
    {
        await using var product = await StartAsync();
        using var database = new TestDatabase(product.Database);
        Refuse(product, status, number);

        var answer = await StartJobAsync(product);
        Assert.True(answer.Status is 200 or 202, answer.Text);

        await Eventually.PassesAsync(async () => Assert.Equal("failed", await database.ScalarAsync("SELECT state FROM portaqor.job")));
        Assert.Equal("invalid", await database.ScalarAsync("SELECT error_code FROM portaqor.job"));
        Assert.Equal(1, WritesOf(product.Dataverse));
    }
}
