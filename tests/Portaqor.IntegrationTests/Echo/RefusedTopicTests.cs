using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>A page that tries what it may not follow is seen by the defender.</summary>
public sealed class RefusedTopicTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Refused_topics_leave_one_line_with_site_and_contact_and_no_keys()
    {
        await using var world = await EchoWorld.StartAsync(postgres);
        var contact = Guid.CreateVersion7();
        world.Rules.Refuse(contact, "topic/secret-key-1");
        object[] scopes = [new { name = "topic", key = "secret-key-1" }, new { name = "topic", key = "open" }, new { name = "made-up", key = "secret-key-2" }];

        var (status, _) = await world.AskAsync(contact, scopes, [Guid.CreateVersion7()]);

        Assert.Equal(200, status);
        var line = Assert.Single(world.First.Logs.Entries, entry => entry.Contains("that it may not", StringComparison.Ordinal));
        foreach (var part in (string[])["Warning", "3 ", "1 jobs", "topic", "Site=customers", $"Originator=contact:{contact:D}"]) Assert.Contains(part, line, StringComparison.Ordinal);
        foreach (var part in (string[])["secret-key", "made-up"]) Assert.DoesNotContain(part, line, StringComparison.Ordinal);
    }
}
