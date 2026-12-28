using System.Text.Json;

namespace Portaqor.Tests;

/// <summary>What an application needs to test its own code without a host: rows, answers of evaluators, and refusals of several fields.</summary>
public sealed class ConsumerTestApiTests
{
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
        var values = new Dictionary<string, object?>
        {
            ["statuscode"] = 2, ["statuscode@label"] = "Closed", ["smp_kind"] = Status.Open, ["smp_accountid"] = new RowReference("account", account), ["smp_title"] = null,
        };

        var row = Row.Create("smp_case", id, values);
        values["statuscode"] = 3;

        Assert.Equal(("smp_case", id), (row.Table, row.Id));
        Assert.Equal(2, row.Get<int?>("statuscode"));
        Assert.Equal("Closed", row.Get<string>("statuscode@label"));
        Assert.Equal(Status.Open, row.Get<Status>("smp_kind"));
        Assert.Equal(account, row.Get<Guid?>("smp_accountid"));
        Assert.Null(row.Get<string>("smp_title"));
        Assert.Equal(2, JsonSerializer.SerializeToElement(row).GetProperty("statuscode").GetInt32());
        // As with a row of Dataverse, a column that was not read is a mistake and not null.
        Assert.Throws<InvalidOperationException>(() => row.Get<string>("smp_note"));
        Assert.ThrowsAny<ArgumentException>(() => Row.Create(" ", id, values));
        Assert.ThrowsAny<ArgumentException>(() => Row.Create("smp_case", id, new Dictionary<string, object?> { [""] = 1 }));
        Assert.ThrowsAny<Exception>(() => Row.Create("smp_case", id, new Dictionary<string, object?> { ["smp_odd"] = new object() }));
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
