using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Admin;
using Portaqor.IntegrationTests.Files;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.Storage;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Vestige;

/// <summary>What the whole product leaves in the audit.</summary>
public sealed class AuditedWorkTests(PostgresFixture postgres)
{
    private const string Mark = "MARKED";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed record Change(Guid RecordId, string Text);

    [Fact]
    public async Task Audit_notes_hide_credentials_even_across_the_length_limit()
    {
        const string credential = "invented-client-credential";
        await using var world = await NoteWorld.StartAsync(
            postgres,
            register: p => p.Operation<Change, None>("case.inspect")
                .OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).ReadOnly().RequireAudit()
                .Handle((context, _, _) =>
                {
                    context.AddAuditNote(new string('a', 490) + credential);
                    context.AddAuditNote("Portaqor-Job-Key: private-job-credential");
                    context.AddAuditNote("Idempotency-Key: private-request-credential");
                    return Task.FromResult(None.Value);
                }),
            settings: [
                ("Admin:ClientId", "staff"), ("Admin:ClientSecret", credential),
                ("Admin:TenantId", "11111111-1111-1111-1111-111111111111"), ("Admin:PublicUrl", "https://staff.example.com"),
            ]);

        using var response = await world.PostAsync("operations/case.inspect", world.Ada, NoteWorld.Json(new Change(world.Case, "read")));
        Assert.True(response.IsSuccessStatusCode);
        var stored = await world.QueryAsync<string>("SELECT detail::text FROM portaqor.audit_entry WHERE operation = 'operation case.inspect'");
        Assert.Contains(new string('a', 490) + "[removed]", stored, StringComparison.Ordinal);
        Assert.Contains("Portaqor-Job-Key: [removed]", stored, StringComparison.Ordinal);
        Assert.Contains("Idempotency-Key: [removed]", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("private-", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("invented", stored, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(20, null)]
    [InlineData(21, "[left out: 1 more, because an entry has at most 20 notes]")]
    [InlineData(1_300, "[left out: 1280 more, because an entry has at most 20 notes]")]
    public async Task Audit_notes_beyond_the_limits_leave_a_visible_sign(int count, string? sign)
    {
        await using var world = await NoteWorld.StartAsync(postgres, register: p => p.Operation<Change, None>("case.inspect")
            .OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).ReadOnly().RequireAudit()
            .Handle((context, _, _) =>
            {
                context.AddAuditNote(new string('a', 500));
                context.AddAuditNote(new string('b', 501));
                // Half of a character would be no valid text.
                context.AddAuditNote(new string('c', 493) + "😀 and more");
                for (var note = 4; note <= count; note++) context.AddAuditNote($"note {note}");
                return Task.FromResult(None.Value);
            }));

        using var response = await world.PostAsync("operations/case.inspect", world.Ada, NoteWorld.Json(new Change(world.Case, "read")));
        Assert.True(response.IsSuccessStatusCode);
        var stored = JsonElement.Parse(await world.QueryAsync<string>("SELECT detail::text FROM portaqor.audit_entry WHERE operation = 'operation case.inspect'"))
            .GetProperty("notes").EnumerateArray().Select(note => note.GetString()!).ToList();
        string[] expected = [new('a', 500), new string('b', 494) + " [cut]", new string('c', 493) + " [cut]", .. Enumerable.Range(4, 17).Select(note => $"note {note}")];
        Assert.Equal(sign is null ? expected : [.. expected, sign], stored);
    }

    [Fact]
    public async Task The_audit_has_the_ids_of_contacts_and_neither_names_nor_addresses()
    {
        await using var world = await NoteWorld.StartAsync(
            postgres,
            prepare: world =>
            {
                foreach (var contact in (Guid[])[world.Ada, world.Eve])
                    world.Dataverse.Update("contact", contact, new { firstname = Mark, lastname = Mark, fullname = $"{Mark} {Mark}", emailaddress1 = $"{Mark}@example.test" });
                world.Dataverse.Update("smp_case", world.Case, new { smp_title = Mark });
                world.Site.SetRights(world.CasePermission, Rights.All);
            },
            register: p =>
            {
                p.Operation<Change, None>("case.change").OnRecord("smp_case", input => input.RecordId, Privilege.Read | Privilege.Write).Allow(Rule.Baseline()).Writes("smp_title").RequireAudit()
                    .Handle(async (context, input, cancellationToken) =>
                    {
                        if (input.Text.EndsWith('!')) throw new InvalidOperationException($"{input.Text} is wrong.");
                        await context.Record.UpdateAsync(new { smp_title = input.Text }, cancellationToken);
                        return None.Value;
                    });
                p.Job<Change, string>("case.follow").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages().Attempts(1)
                    .Handle((_, input, _) => input.Text.EndsWith('!') ? throw new PermanentJobException(input.Text) : Task.FromResult(input.Text));
            });
        var uploaded = await world.UploadAsync(world.Ada, $"{Mark}.pdf", TestContent.Pdf(10));
        var file = new { recordId = world.Case, fileId = uploaded.Json.GetProperty("id").GetGuid() };
        Assert.Equal(200, (await world.RunAsync("replace", world.Ada, file, ($"{Mark}-2.pdf", TestContent.Pdf(10)))).Status);
        Assert.Equal(200, (await world.RunAsync("delete", world.Ada, file)).Status);
        Assert.Equal("403 denied", (await world.UploadAsync(world.Eve, $"{Mark}.pdf", TestContent.Pdf(10))).Outcome);
        foreach (var (contact, text, status) in ((Guid, string, int)[])[(world.Ada, Mark, 200), (world.Ada, $"{Mark}!", 500), (world.Eve, Mark, 403)])
        {
            Assert.Equal(status, await PostAsync("operations/case.change", contact, text));
            Assert.Equal(status == 403 ? 403 : 202, await PostAsync("jobs/case.follow", contact, text));
        }

        await Eventually.PassesAsync(async () => Assert.Equal(2, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.job WHERE finished_at IS NOT NULL")));
        await Eventually.PassesAsync(async () => Assert.Equal(0, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry WHERE outcome IS NULL")));

        var stored = await world.QueryAsync<string>("SELECT string_agg(a::text, E'\\n') FROM portaqor.audit_entry a");
        Assert.DoesNotContain(Mark, stored, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"{world.Ada:D}", stored, StringComparison.Ordinal);
        foreach (var work in (string[])["case.files.upload", "case.files.replace", "case.files.delete", "case.change", "case.follow"]) Assert.Contains(work, stored, StringComparison.Ordinal);

        async Task<int> PostAsync(string path, Guid contact, string text)
        {
            using var response = await world.PostAsync(path, contact, NoteWorld.Json(new Change(world.Case, text)));
            return (int)response.StatusCode;
        }
    }

    [Fact]
    public async Task Audited_work_of_a_killed_server_has_an_unknown_outcome()
    {
        await using var world = await NoteWorld.StartAsync(postgres);
        await using var host = await ProductProcess.StartAsync(Path.Combine(NoDiskTests.Program, "FileHost.dll"), NoDiskTests.Settings(world));
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var call = http.SendAsync(world.Request(host.Url, world.Ada, "operations/case.hang", NoteWorld.Json(new { recordId = world.Case })), Token);
        await Eventually.PassesAsync(async () => Assert.Equal(1, await world.QueryAsync<long>("SELECT count(*) FROM portaqor.audit_entry")));

        await host.KillAsync();

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => call);
        // Another instance shows it. While the work could still run, nobody says that its outcome is unknown.
        var staff = new AdminQueries(world.Product.Services.GetRequiredService<IDatabase>());
        Assert.Empty((await staff.AuditAsync(new ListFilter { Unknown = true }, Token)).Rows);
        var entry = Assert.Single((await staff.AuditAsync(new ListFilter(), Token)).Rows);
        Assert.Equal(("operation case.hang", world.Ada, null, false), (entry.Text("operation"), entry.Id("contact_id"), entry.Text("outcome"), entry.Is("unknown")));
        Assert.InRange(await world.QueryAsync<double>("SELECT extract(epoch FROM due_at - intended_at)::float8 FROM portaqor.audit_entry"), 10, 120);

        await world.QueryAsync<Guid>("UPDATE portaqor.audit_entry SET due_at = now() RETURNING id");
        Assert.True(Assert.Single((await staff.AuditAsync(new ListFilter { Unknown = true }, Token)).Rows).Is("unknown"));
    }
}
