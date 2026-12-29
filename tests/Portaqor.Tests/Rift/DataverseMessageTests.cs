using System.Text;
using System.Text.Json.Nodes;
using Portaqor.Rift;
using Portaqor.Tether;

namespace Portaqor.Tests.Rift;

/// <summary>The form of recorded webhooks, with invented values.</summary>
public sealed class DataverseMessageTests
{
    private static readonly Guid Organization = Guid.NewGuid();
    private static readonly Guid Operation = Guid.NewGuid();
    private static readonly Guid Step = Guid.NewGuid();
    private static readonly Guid Row = Guid.NewGuid();
    private static readonly Guid Person = Guid.NewGuid();
    private static readonly ApplicationIdentity Own = new(Guid.NewGuid(), Guid.NewGuid(), Organization);

    [Fact]
    public void An_update_names_row_columns_and_time()
    {
        var message = Read(Body());

        Assert.Equal((Organization, 1, Person), (message.OrganizationId, message.Depth, message.InitiatingUserId));
        Assert.Equal(("Update", new RowReference("smp_case", Row), new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero)), (message.Change!.Message, message.Change.Row, message.Change.OccurredAt));
        Assert.Equal(["smp_title", "modifiedonbehalfby"], message.Change.Columns);
        Assert.Equal($"{Organization:D}|{Operation:D}|{Step:D}|Update|{Row:D}", message.EventId);
    }

    [Fact]
    public void A_large_change_keeps_just_the_column_names_in_order()
    {
        var body = Body(root =>
        {
            var attributes = Attributes(root);
            attributes.Clear();
            for (var index = 0; index < 2048; index++)
                attributes.Add(new JsonObject { ["key"] = $"smp_column{index}", ["value"] = 1 });
        });
        Read(body);
        var least = long.MaxValue;
        for (var pass = 0; pass < 3; pass++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var columns = Read(body).Change!.Columns;
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(2048, columns.Count);
            Assert.Equal("smp_column0", columns[0]);
            Assert.Equal("smp_column2047", columns[^1]);
        }

        Assert.True(least < 170 * 1024, $"{least} bytes for the column names");
    }

    [Fact]
    public void Each_part_of_the_key_makes_another_event()
    {
        var ids = new[]
        {
            Body(), Body(body => body["OrganizationId"] = Guid.NewGuid()), Body(body => body["OperationId"] = Guid.NewGuid()), Body(body => body["OwningExtension"]!["Id"] = Guid.NewGuid()),
            Body(body => body["MessageName"] = "Delete"), Body(body => body["PrimaryEntityId"] = Guid.NewGuid()),
        }.Select(body => Read(body).EventId).ToList();

        Assert.Equal(6, ids.Distinct().Count());
        // Shared by all rows of a bulk call, so it says nothing.
        Assert.Equal(ids[0], Read(Body(body => body["CorrelationId"] = Guid.NewGuid())).EventId);
    }

    [Theory]
    [InlineData("/Date(1798020000000)/", 1798020000000)]
    // The number is UTC, whatever follows.
    [InlineData("/Date(1798020000000+0200)/", 1798020000000)]
    [InlineData("/Date(1798020000000-0500)/", 1798020000000)]
    public void A_date_is_read_in_its_old_form(string text, long expected) =>
        Assert.Equal(expected, Read(Body(body => body["OperationCreatedOn"] = text)).Change!.OccurredAt.ToUnixTimeMilliseconds());

    [Theory]
    [InlineData("2026-12-22T10:00:00Z")]
    [InlineData("/Date()/")]
    [InlineData("/Date(17)")]
    [InlineData("/Date(-5)/")]
    [InlineData("/Date(99999999999999999999)/")]
    [InlineData("/Date(999999999999999999)/")]
    [InlineData("")]
    public void Another_form_of_a_date_is_refused(string text) => IsInvalid(Body(body => body["OperationCreatedOn"] = text));

    [Fact]
    public void Only_a_direct_change_by_one_of_the_two_applications_is_an_own_one()
    {
        // As itself
        Assert.True(Read(Body(body => body["InitiatingUserId"] = Own.PagesUserId)).IsOwn(Own));
        Assert.True(Read(Body(body => body["InitiatingUserId"] = Own.JobsUserId)).IsOwn(Own));
        // Somebody else, in whose change a column names Portaqor: it never acts for another user, so such a column says nothing.
        Assert.False(Read(Body(behalf: Own.PagesUserId)).IsOwn(Own));
        Assert.False(Read(Body()).IsOwn(Own));
        // A plug-in did it because of an own change
        Assert.False(Read(Body(body => (body["Depth"], body["InitiatingUserId"]) = (2, Own.JobsUserId))).IsOwn(Own));
        // Somebody writes the ID of Portaqor into an ordinary column.
        Assert.False(Read(Body(body => Attributes(body).Add(Column("smp_userid", Own.JobsUserId)))).IsOwn(Own));
    }

    [Fact]
    public void A_link_names_the_row_that_it_starts_from()
    {
        var other = Guid.NewGuid();
        var message = Read(Body(body =>
        {
            (body["MessageName"], body["PrimaryEntityName"], body["PrimaryEntityId"]) = ("Associate", "none", Guid.Empty);
            body["InputParameters"] = new JsonArray(new JsonObject { ["key"] = "Target", ["value"] = new JsonObject { ["LogicalName"] = "contact", ["Id"] = other } });
        }));

        Assert.Equal(new RowReference("contact", other), message.Change!.Row);
        Assert.Empty(message.Change.Columns);
    }

    [Fact]
    public void Without_a_system_job_the_request_names_the_event_and_without_both_nothing_does()
    {
        var request = Guid.NewGuid();

        Assert.Contains(request.ToString("D"), Read(Body(body => (body["OperationId"], body["RequestId"]) = (Guid.Empty, request))).EventId, StringComparison.Ordinal);
        IsInvalid(Body(body => (body["OperationId"], body["RequestId"]) = (Guid.Empty, null)));
        IsInvalid(Body(body => (body["OperationId"], body["RequestId"]) = (Guid.Empty, Guid.Empty)));
        IsInvalid(Body(body => (body["PrimaryEntityId"], body["InputParameters"]) = (Guid.Empty, new JsonArray())));
    }

    [Fact]
    public void Every_other_body_is_refused_and_not_an_error_of_the_product()
    {
        foreach (var text in (string[])["", "null", "[]", "{}", "\"x\"", "{", new string('[', 300)]) IsInvalid(Encoding.UTF8.GetBytes(text));
        foreach (var name in (string[])["OrganizationId", "OwningExtension", "MessageName", "PrimaryEntityName", "PrimaryEntityId", "OperationId", "OperationCreatedOn", "Depth", "InitiatingUserId"])
        {
            IsInvalid(Body(body => body.Remove(name)));
            IsInvalid(Body(body => body[name] = new JsonArray()));
        }

        // A name that appears twice means two things.
        IsInvalid(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Body()).Replace("\"Depth\":1", "\"Depth\":1,\"Depth\":2", StringComparison.Ordinal)));
    }

    private static DataverseMessage Read(byte[] body)
    {
        var message = DataverseMessage.Read(body);
        Assert.NotNull(message.Change);
        return message;
    }

    private static void IsInvalid(byte[] body) => Assert.Equal(ErrorCode.Invalid, Assert.Throws<PortaqorException>(() => Read(body)).Code);

    private static JsonArray Attributes(JsonObject body) => body["InputParameters"]![0]!["value"]!["Attributes"]!.AsArray();

    private static JsonObject Column(string name, Guid user) => new() { ["key"] = name, ["value"] = new JsonObject { ["LogicalName"] = "systemuser", ["Id"] = user } };

    private static byte[] Body(Action<JsonObject>? change = null, Guid? behalf = null)
    {
        var body = new JsonObject
        {
            ["OrganizationId"] = Organization, ["OperationId"] = Operation, ["RequestId"] = Guid.NewGuid(), ["CorrelationId"] = Guid.NewGuid(), ["MessageName"] = "Update", ["Depth"] = 1,
            ["PrimaryEntityName"] = "smp_case", ["PrimaryEntityId"] = Row, ["UserId"] = Person, ["InitiatingUserId"] = Person, ["OperationCreatedOn"] = "/Date(1797933600000+0000)/",
            ["OwningExtension"] = new JsonObject { ["Id"] = Step, ["LogicalName"] = "sdkmessageprocessingstep" },
            ["InputParameters"] = new JsonArray(new JsonObject
            {
                ["key"] = "Target",
                ["value"] = new JsonObject
                {
                    ["LogicalName"] = "smp_case", ["Id"] = Row,
                    ["Attributes"] = new JsonArray(new JsonObject { ["key"] = "smp_title", ["value"] = "x" }, behalf is { } user ? Column("modifiedonbehalfby", user) : new JsonObject { ["key"] = "modifiedonbehalfby", ["value"] = null }),
                },
            }),
        };
        change?.Invoke(body);
        return Encoding.UTF8.GetBytes(body.ToJsonString());
    }
}
