using Portaqor.Tether;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>Change tracking.</summary>
public sealed class ChangeTests : IAsyncLifetime
{
    private static readonly string[] Columns = ["smp_title", "smp_accountid"];

    private TetherWorld _world = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private FakeDataverse Dataverse => _world.Dataverse;

    public async ValueTask InitializeAsync()
    {
        var dataverse = await TetherWorld.DataverseAsync();
        dataverse.Tables["smp_case"].ChangeTracking();
        _world = await TetherWorld.StartAsync(dataverse: dataverse);
    }

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        await Dataverse.DisposeAsync();
    }

    private Task<ChangePage> ReadAsync(string? marker, IReadOnlyCollection<string>? columns = null) => _world.Application.ReadChangesAsync(_world.Environment, "smp_case", columns ?? Columns, marker, Token);

    /// <summary>All pages until nothing more is known.</summary>
    private async Task<(List<Row> Changed, List<Guid> Deleted, string Marker, int Pages)> ReadAllAsync(string? marker)
    {
        var changed = new List<Row>();
        var deleted = new List<Guid>();
        for (var pages = 1; ; pages++)
        {
            var page = await ReadAsync(marker);
            Assert.False(page.MustReadAgain);
            changed.AddRange(page.Changed);
            deleted.AddRange(page.Deleted);
            marker = page.Marker!;
            if (!page.HasMore) return (changed, deleted, marker, pages);
        }
    }

    [Fact]
    public async Task First_come_all_rows_and_then_the_changes_and_deletions()
    {
        var account = Dataverse.Add("account", new { name = "North" });
        var ids = Enumerable.Range(0, 1201).Select(i => Dataverse.Add("smp_case", new { smp_title = $"T{i}", smp_accountid = account })).ToList();

        var first = await ReadAllAsync(null);
        Assert.Equal(ids.Order(), first.Changed.Select(row => row.Id).Order());
        Assert.Equal(3, first.Pages);
        var row = first.Changed.Single(row => row.Id == ids[7]);
        Assert.Equal(("T7", account), (row.Get<string>("smp_title"), row.Get<Guid>("smp_accountid")));

        Assert.Empty((await ReadAllAsync(first.Marker)).Changed);
        Dataverse.Update("smp_case", ids[3], new { smp_title = "changed" });
        Dataverse.Delete("smp_case", ids[4]);
        var added = Dataverse.Add("smp_case", new { smp_title = "added" });
        var second = await ReadAllAsync(first.Marker);
        Assert.Equal(new[] { ids[3], added }.Order(), second.Changed.Select(row => row.Id).Order());
        Assert.Equal([ids[4]], second.Deleted);
        // A marker can be used again, for a run that ended before it was stored.
        Assert.Equal(2, (await ReadAllAsync(first.Marker)).Changed.Count);
        Assert.Empty((await ReadAllAsync(second.Marker)).Changed);
        // As the application user for jobs, and with named columns.
        Assert.All(Dataverse.Requests.Operations.Where(request => request.Table == "smp_case"), request =>
        {
            Assert.Equal("jobs", request.Caller);
            Assert.Contains("$select=", request.DecodedAddress, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task An_unusable_marker_means_reading_everything_again()
    {
        Dataverse.Add("smp_case", new { smp_title = "x" });
        var marker = (await ReadAllAsync(null)).Marker;

        // Other columns: the rows that did not change would miss the new one.
        var other = await ReadAsync(marker, ["smp_title", "smp_priority"]);
        Assert.True(other.MustReadAgain);
        Assert.Empty(other.Changed);
        // The order of the columns is no difference.
        Assert.False((await ReadAsync(marker, ["smp_accountid", "smp_title"])).MustReadAgain);

        Dataverse.ExpireChangeTracking();
        var expired = await ReadAsync(marker);
        Assert.Equal((true, null, false), (expired.MustReadAgain, expired.Marker, expired.HasMore));
        Assert.Single((await ReadAllAsync(null)).Changed);
        Assert.True((await ReadAsync("nonsense")).MustReadAgain);
    }

    [Theory]
    [InlineData("deltaLink")]
    [InlineData("value")]
    public async Task An_answer_without_a_marker_is_no_answer(string missing)
    {
        Dataverse.Add("smp_case", new { smp_title = "x" });
        await ReadAllAsync(null);
        Dataverse.Faults.Next(Fault.ChangedBody(text => text.Replace(missing, "other", StringComparison.Ordinal)));

        Assert.Equal(ErrorCode.Failed, (await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(null))).Code);
    }

    [Fact]
    public async Task Another_error_is_no_expired_marker()
    {
        var marker = (await ReadAllAsync(null)).Marker;
        Dataverse.Faults.Add(Fault.Error(400, "0x80040216", "x"), _ => true);

        Assert.Equal(ErrorCode.Failed, (await Assert.ThrowsAsync<PortaqorException>(() => ReadAsync(marker))).Code);
    }
}
