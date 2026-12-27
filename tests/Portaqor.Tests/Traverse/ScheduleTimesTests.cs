using System.Globalization;
using Cronos;
using Portaqor.Definitions;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.Tests.Traverse;

public sealed class ScheduleTimesTests
{
    private static ScheduleDefinition Schedule(string cron, string zone = "Etc/UTC", Missed missed = Missed.Skip) =>
        new("test", cron, CronExpression.Parse(cron), TimeZoneInfo.FindSystemTimeZoneById(zone), "job", 1, 5, null, missed, []);

    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text + "Z", CultureInfo.InvariantCulture);

    [Theory]
    // Kyiv, the clock goes from 03:00 to 04:00 at 01:00 UTC. The skipped 03:30 runs at the next valid moment.
    [InlineData("30 3 * * *", "Europe/Kyiv", "2027-03-27T00:00", "2027-03-27T01:30 2027-03-28T01:00 2027-03-29T00:30")]
    // From 04:00 back to 03:00 at 01:00 UTC. 03:30 comes twice, the daily job once.
    [InlineData("30 3 * * *", "Europe/Kyiv", "2027-10-30T00:00", "2027-10-30T00:30 2027-10-31T00:30 2027-11-01T01:30")]
    [InlineData("*/30 * * * *", "Europe/Kyiv", "2027-03-28T00:20", "2027-03-28T00:30 2027-03-28T01:00 2027-03-28T01:30 2027-03-28T02:00")]
    [InlineData("*/30 * * * *", "Europe/Kyiv", "2027-10-31T00:20", "2027-10-31T00:30 2027-10-31T01:00 2027-10-31T01:30 2027-10-31T02:00 2027-10-31T02:30")]
    // Lord Howe Island changes by half an hour: from 02:00 to 02:30, and from 02:00 back to 01:30.
    [InlineData("15 2 * * *", "Australia/Lord_Howe", "2027-10-01T12:00", "2027-10-01T15:45 2027-10-02T15:30 2027-10-03T15:15")]
    [InlineData("45 1 * * *", "Australia/Lord_Howe", "2027-04-02T12:00", "2027-04-02T14:45 2027-04-03T14:45 2027-04-04T15:15")]
    [InlineData("*/30 * * * *", "Australia/Lord_Howe", "2027-04-03T14:10", "2027-04-03T14:30 2027-04-03T15:00 2027-04-03T15:30 2027-04-03T16:00")]
    [InlineData("*/30 * * * *", "Australia/Lord_Howe", "2027-10-02T14:40", "2027-10-02T15:00 2027-10-02T15:30 2027-10-02T16:00")]
    public void Schedules_follow_the_clock_of_their_zone(string cron, string zone, string start, string expected)
    {
        var schedule = Schedule(cron, zone);
        var times = new List<DateTimeOffset>();
        for (DateTimeOffset? next = Utc(start); times.Count < expected.Split(' ').Length; times.Add(next!.Value)) next = ScheduleTimes.NextAfter(schedule, next!.Value);
        Assert.Equal(expected.Split(' ').Select(Utc), times);
        Assert.All(times, time => Assert.Equal(TimeSpan.Zero, time.Offset));
    }

    [Theory]
    // On time, also a little late.
    [InlineData(Missed.Skip, "2027-05-05T10:00:01", true, 0, "2027-05-05T10:00", "2027-05-05T11:00")]
    [InlineData(Missed.Skip, "2027-05-05T10:05", true, 0, "2027-05-05T10:00", "2027-05-05T11:00")]
    [InlineData(Missed.Skip, "2027-05-05T10:05:01", false, 1, "2027-05-05T10:00", "2027-05-05T11:00")]
    [InlineData(Missed.RunOnce, "2027-05-05T10:05:01", true, 0, "2027-05-05T10:00", "2027-05-05T11:00")]
    // Three have passed.
    [InlineData(Missed.Skip, "2027-05-05T12:30", false, 3, "2027-05-05T12:00", "2027-05-05T13:00")]
    [InlineData(Missed.RunOnce, "2027-05-05T12:30", true, 2, "2027-05-05T12:00", "2027-05-05T13:00")]
    // The newest one is on time, the others are missed in both cases.
    [InlineData(Missed.Skip, "2027-05-05T12:00:10", true, 2, "2027-05-05T12:00", "2027-05-05T13:00")]
    public void Missed_times_are_skipped_or_made_up_once(Missed missed, string now, bool isStarted, int skipped, string due, string next)
    {
        var plan = ScheduleTimes.Of(Schedule("0 * * * *", missed: missed), Utc("2027-05-05T10:00"), Utc(now));
        Assert.Equal(new ScheduleTimes(Utc(due), Utc(next), isStarted, skipped), plan);
    }

    [Fact]
    public void A_late_occurrence_can_be_queued_until_the_grace_period_ends()
    {
        var schedule = Schedule("0 * * * *") with { Grace = TimeSpan.FromMinutes(20) };
        var first = Utc("2027-05-05T10:00");
        var latest = first.AddHours(2);
        Assert.Equal(new ScheduleTimes(latest, latest.AddHours(1), true, 2), ScheduleTimes.Of(schedule, first, latest + schedule.Grace));
        Assert.Equal(new ScheduleTimes(latest, latest.AddHours(1), false, 3), ScheduleTimes.Of(schedule, first, (latest + schedule.Grace).AddTicks(1)));
    }

    [Fact]
    public void A_schedule_can_have_no_next_time()
    {
        // 30 February.
        Assert.Null(ScheduleTimes.NextAfter(Schedule("0 0 30 2 *"), Utc("2027-01-01T00:00")));
    }
}
