using System.Net;
using Npgsql;
using Portaqor.TestKit;
using Portaqor.IntegrationTests.Storage;

namespace Portaqor.IntegrationTests.Admin;

/// <summary>Staff's audit entries when the answer of the commit that stores one is lost: each is there once, and the answer to staff is right.</summary>
public sealed class LostAuditTests(PostgresFixture postgres)
{
    private const string Count = "SELECT count(*) FROM portaqor.audit_entry WHERE operation = $1 AND originator_kind = 'staff' AND outcome = $2";

    [Fact]
    public async Task Every_change_of_staff_done_or_refused_is_entered_once()
    {
        var database = new NpgsqlConnectionStringBuilder(await Schema.CreateDatabaseAsync(postgres)) { Timeout = 5 };
        await using var cut = new CutConnection(database.Port);
        database.Port = cut.Port;
        await using var site = await StaffSite.StartAsync(postgres, database: database.ConnectionString);
        await StoredWorld.AddAsync(site.Source, site.Product.Services);
        var browser = await site.SignInAsync(StaffSite.Ana);

        foreach (var (address, body, name) in StaffChanges.All)
        {
            cut.CutAnswerTo(CutConnection.StoresAudit);
            var (status, message) = await browser.PostAsync(address, body);

            Assert.True(status == HttpStatusCode.OK && cut.HasCutAnswer, $"{address}: {status} {message}");
            Assert.Equal(1L, await site.Source.ScalarAsync<long>(Count, $"staff {name}", "succeeded"));
        }

        // The same again is too late. Only the log can be switched on twice.
        foreach (var (address, body, name) in StaffChanges.All.Where(change => change.Name != "log.detail"))
        {
            cut.CutAnswerTo(CutConnection.StoresAudit);
            var (status, message) = await browser.PostAsync(address, body);

            Assert.True(status is HttpStatusCode.Conflict or HttpStatusCode.NotFound && cut.HasCutAnswer, $"{address}: {status} {message}");
            Assert.Equal(1L, await site.Source.ScalarAsync<long>(Count, $"staff {name}", "failed"));
        }
    }
}
