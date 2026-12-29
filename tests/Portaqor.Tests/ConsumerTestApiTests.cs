using System.Text.Json;
using Portaqor.Pipeline;

namespace Portaqor.Tests;

/// <summary>What an application needs to test its own code without a host: rows, answers of evaluators, and refusals of several fields.</summary>
public sealed class ConsumerTestApiTests
{
    [Fact]
    public void A_reason_is_a_name_and_details_are_JSON()
    {
        Assert.Equal("lines_closed", new PermanentJobException("Closed.") { Reason = "lines_closed" }.Reason);
        foreach (var wrong in new[] { "", "two words", "geschloßen", new string('x', 101) })
        {
            Assert.Throws<ArgumentException>(() => new PermanentJobException("Closed.") { Reason = wrong });
            Assert.Throws<ArgumentException>(() => new PortaqorException(ErrorCode.Invalid, "Closed.") { Reason = wrong });
        }

        Assert.ThrowsAny<Exception>(() => new PermanentJobException("Closed.") { Details = new { Type = typeof(string) } });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(256)]
    [InlineData(4094)]
    public void Failure_details_include_exactly_the_JSON_bytes(int length)
    {
        var value = new string('a', length);
        var call = new PortaqorException(ErrorCode.Conflict, "closed") { Details = value };
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(value), call.DetailsJson);
    }

    [Fact]
    public void Omitted_details_leave_no_second_copy_on_the_exception()
    {
        foreach (var value in new object[] { new string('x', 4095), new byte[4096], new { Lines = Enumerable.Range(1, 20000).ToArray() } })
        {
            var call = new PortaqorException(ErrorCode.Conflict, "closed") { Details = value };
            var job = new PermanentJobException("closed") { Details = value };
            Assert.Null(call.DetailsJson);
            Assert.Null(job.DetailsJson);
            Assert.True(PageFailure.Of(call)!.DetailsOmitted);
            Assert.True(PageFailure.Of(job)!.DetailsOmitted);
        }
    }

    [Fact]
    public void Oversized_details_are_still_checked_for_invalid_values()
    {
        var large = Enumerable.Range(1, 20000).ToArray();
        Assert.Throws<NotSupportedException>(() => new PermanentJobException("closed") { Details = new { Lines = large, Invalid = typeof(int) } });
    }

    private enum Status
    {
        Open = 1,
    }

    [Fact]
    public void Every_answer_of_an_evaluator_can_be_told_apart()
    {
        var id = Guid.NewGuid();
        var (deny, allow, only, all, follow) = (AccessAnswer.Deny("No delegation."), AccessAnswer.Allow(), AccessAnswer.AllowOnly(id), AccessAnswer.AllowAll(), AccessAnswer.FollowRule());

        Assert.Equal(
            [AccessAnswerKind.Deny, AccessAnswerKind.Allow, AccessAnswerKind.AllowOnly, AccessAnswerKind.AllowAll, AccessAnswerKind.FollowRule],
            new[] { deny, allow, only, all, follow }.Select(answer => answer.Kind));
        Assert.Equal("No delegation.", deny.Reason);
        Assert.Equal([id], only.RecordIds);
        Assert.Empty(allow.RecordIds);
        // An answer that nobody filled in must never allow.
        Assert.Equal(AccessAnswerKind.Deny, default(AccessAnswerKind));
    }

    [Fact]
    public void A_row_is_made_from_plain_values()
    {
        var (id, account) = (Guid.NewGuid(), Guid.NewGuid());
        int[] tags = [1, 2];
        var values = new Dictionary<string, object?>
        {
            ["smp_count"] = 5L, ["smp_long"] = 5_000_000_000L, ["smp_tags"] = tags, ["smp_due"] = new DateOnly(2026, 1, 2), ["statuscode"] = 2, ["statuscode@label"] = "Closed", ["smp_kind"] = Status.Open, ["smp_accountid"] = new RowReference("account", account), ["smp_title"] = null,
        };

        var row = Row.Create("smp_case", id, values);
        values["statuscode"] = 3;
        tags[0] = 9;

        Assert.Equal(("smp_case", id), (row.Table, row.Id));
        Assert.Equal(2, row.Get<int?>("statuscode"));
        Assert.Equal("Closed", row.Get<string>("statuscode@label"));
        Assert.Equal(Status.Open, row.Get<Status>("smp_kind"));
        Assert.Equal(account, row.Get<Guid?>("smp_accountid"));
        Assert.Null(row.Get<string>("smp_title"));
        Assert.Equal((5, 5L, 5_000_000_000L), (row.Get<int>("smp_count"), row.Get<long>("smp_count"), row.Get<long>("smp_long")));
        Assert.Equal([1, 2], row.Get<int[]>("smp_tags")!);
        Assert.Equal(new DateOnly(2026, 1, 2), row.Get<DateOnly?>("smp_due"));
        Assert.Equal(2, JsonSerializer.SerializeToElement(row).GetProperty("statuscode").GetInt32());
        // As with a row of Dataverse, a column that was not read is a mistake and not null.
        Assert.Throws<InvalidOperationException>(() => row.Get<string>("smp_note"));
        Assert.ThrowsAny<ArgumentException>(() => Row.Create(" ", id, values));
        Assert.ThrowsAny<ArgumentException>(() => Row.Create("smp_case", id, new Dictionary<string, object?> { [""] = 1 }));
        Assert.ThrowsAny<Exception>(() => Row.Create("smp_case", id, new Dictionary<string, object?> { ["smp_odd"] = new object() }));
    }

    /// <summary>A test double of <see cref="ILive"/> sees who was addressed, and one of <see cref="IPortalIdentityVerifier"/> can say who calls.</summary>
    [Fact]
    public void An_audience_shows_its_recipients_and_an_identity_can_be_made()
    {
        var (contact, until) = (Guid.NewGuid(), DateTimeOffset.UtcNow);
        var audience = new LiveAudience(["Manager", "Manager"], [contact, contact]);
        Assert.Equal(["Manager"], audience.Roles);
        Assert.Equal([contact], audience.Contacts);

        var identity = new PortalIdentity(TestModel.Create(_ => { }).Sites.Sites[0].Info, contact, until);
        Assert.Equal((contact, until), (identity.ContactId, identity.ExpiresAt));
    }

    [Fact]
    public void Several_fields_are_refused_together()
    {
        var fields = new Dictionary<string, string[]> { ["from"] = ["Choose a date."], ["to"] = ["Choose a date.", "This is before the start."] };

        var refusal = PortaqorException.InvalidFields(fields);
        fields["from"][0] = "changed";
        fields.Clear();

        Assert.Equal(ErrorCode.Invalid, refusal.Code);
        Assert.Equal(["from", "to"], refusal.Fields!.Keys.Order());
        Assert.Equal(["Choose a date."], refusal.Fields["from"]);
        Assert.ThrowsAny<ArgumentException>(() => PortaqorException.InvalidFields(null!));
        foreach (var wrong in new Dictionary<string, string[]>[] { [], new() { [" "] = ["x"] }, new() { ["a"] = [] }, new() { ["a"] = [""] }, new() { ["a"] = null! } })
            Assert.ThrowsAny<ArgumentException>(() => PortaqorException.InvalidFields(wrong));
    }
}
