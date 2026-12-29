using Microsoft.Extensions.Time.Testing;
using Portaqor.Admin;
using Portaqor.Scry;

namespace Portaqor.Tests.Admin;

public sealed class DashboardActivityTests
{
    [Fact]
    public void The_server_error_warning_lasts_five_minutes_from_the_latest_failure_in_the_selection()
    {
        var sites = TestModel.Create(settings: TestModel.Named()).Require().Sites;
        var time = new FakeTimeProvider();
        var activity = new DashboardActivity(sites, time);
        var customers = sites.Find("customers")!;
        activity.Record(customers, 500, default);
        time.Advance(TimeSpan.FromSeconds(59));
        activity.Record(customers, 503, default);
        time.Advance(TimeSpan.FromMinutes(4));
        activity.Record(sites.Find("partners")!, 500, default);
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.True(Warned("customers"));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(Warned("customers"));
        Assert.True(Warned(null));

        bool Warned(string? site)
        {
            var at = time.GetUtcNow();
            var space = new AdminRow(new Dictionary<string, int>(StringComparer.Ordinal) { ["file_slots_used"] = 0, ["file_slots"] = 1 }, [0, 10]);
            var snapshot = new DashboardSnapshot(at, [], [], [], [], space, [], new Dictionary<string, bool>(StringComparer.Ordinal),
                0, 0, 0, 0, null, false, activity.Read("main", site, at));
            return DashboardSignal.Find(snapshot, TimeSpan.FromMinutes(1)).Any(signal => signal.Link == "/admin/problems");
        }
    }

    [Theory]
    [InlineData("""{"requests":[]}""", true)]
    [InlineData("""{"requests":[{"environment":"a","site":"b","minutes":[]}],"live":{"total":1,"limit":2,"sites":[]},"later":5}""", true)]
    [InlineData("{}", false)]
    [InlineData("""{"requests":[{"environment":"a","site":"b"}]}""", false)]
    [InlineData("""{"requests":[null]}""", false)]
    [InlineData("""{"requests":[{"environment":"a","site":"b","minutes":[null]}]}""", false)]
    [InlineData("""{"requests":[],"live":{"total":1}}""", false)]
    [InlineData("""{"requests":[],"live":{"sites":[null]}}""", false)]
    [InlineData("""{"requests":[],"services":[{"calls":1}]}""", false)]
    [InlineData("""{"requests":"none"}""", false)]
    [InlineData("[]", false)]
    public void A_report_that_is_damaged_or_of_another_version_counts_as_none(string stored, bool isKnown) =>
        Assert.Equal(isKnown, InstanceReport.Of(new AdminRow(new Dictionary<string, int>(StringComparer.Ordinal) { ["activity"] = 0 }, [stored])).IsKnown);

    [Fact]
    public void Request_totals_and_times_belong_to_the_selected_sites_and_exclude_disconnections_and_job_attempts()
    {
        var sites = TestModel.Create(settings: TestModel.Named()).Require().Sites;
        var time = new FakeTimeProvider();
        var activity = new DashboardActivity(sites, time);
        var customers = sites.Find("customers")!;
        var part = TimeSpan.FromMilliseconds(1);
        activity.Record(customers, 200, new CallParts(10 * part, default, part, part, part, default));
        activity.Record(customers, 403, new CallParts(20 * part, default, default, default, part, default));
        activity.Record(customers, 499, new CallParts(1000 * part, default, part, part, part, default));
        activity.Record(customers, null, new CallParts(500 * part, default, default, default, default, default));
        activity.Record(sites.Find("partners")!, 503, new CallParts(60 * part, default, default, default, default, default));
        activity.Record(sites.Find("shop")!, 500, new CallParts(110 * part, default, default, default, default, default));

        var site = Assert.Single(activity.Read("main", "customers", time.GetUtcNow()));
        Assert.Equal((2L, 1L, 0L, 1L), (site.Requests, site.Rejected, site.Errors, site.Attempts));
        Assert.Equal((1L, 2L, 1L), (site.Dataverse, site.Database, site.Services));
        Assert.Equal(15, site.AverageMs);

        var environment = Assert.Single(activity.Read("main", null, time.GetUtcNow()));
        Assert.Equal((3L, 1L, 1L), (environment.Requests, environment.Rejected, environment.Errors));
        Assert.Equal(30, environment.AverageMs);
        var all = Assert.Single(activity.Read(null, null, time.GetUtcNow()));
        Assert.Equal((4L, 1L, 2L), (all.Requests, all.Rejected, all.Errors));
        Assert.Equal(50, all.AverageMs);
    }

    [Fact]
    public void The_last_thirty_minutes_include_quiet_minutes_and_forget_old_samples_even_after_a_long_gap()
    {
        var sites = TestModel.Create().Require().Sites;
        var time = new FakeTimeProvider();
        var start = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(59));
        var activity = new DashboardActivity(sites, time);
        activity.Record(sites.Sites[0], 503, default);
        time.Advance(TimeSpan.FromSeconds(1));
        activity.Record(sites.Sites[0], 200, default);
        time.Advance(TimeSpan.FromMinutes(29));

        var history = activity.Read(null, null, time.GetUtcNow());
        Assert.Equal(Enumerable.Range(1, 30).Select(i => start.AddMinutes(i)), history.Select(minute => minute.Start));
        Assert.Equal(1, history[0].Requests);
        Assert.Equal(0, history.Sum(minute => minute.Errors));
        Assert.All(history.Skip(1), minute => Assert.Null(minute.AverageMs));

        time.Advance(TimeSpan.FromDays(1));
        activity.Record(sites.Sites[0], 400, default);
        history = activity.Read(null, null, time.GetUtcNow());
        Assert.Equal(30, history.Count);
        Assert.Equal(1, history.Sum(minute => minute.Requests));
        Assert.Equal(1, history[^1].Rejected);
    }
}
