using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using Portaqor.Traverse;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>A page and worker each authorize the order through its contact's membership.</summary>
public sealed class ChildPermissionJobTests(PostgresFixture postgres)
{
    private static readonly Guid Member = Guid.NewGuid(), Senior = Guid.NewGuid(), ChildOnly = Guid.NewGuid(), Neither = Guid.NewGuid();
    private readonly Dictionary<Guid, Guid> _orders = [];
    private readonly TaskCompletionSource _running = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Guid _seniorRole, _childRole, _parent, _child;

    private void Prepare(ProductSite site)
    {
        var data = site.Dataverse;
        data.Table("smp_Membership", t => t.Lookup("smp_ContactId", "contact", "smp_contact_membership"), name: "smp_Name");
        data.Table("smp_Order", t => t.Integer("smp_State").Lookup("smp_MembershipId", "smp_membership", "smp_membership_order"), name: "smp_Name");
        foreach (var contact in new[] { Member, Senior, ChildOnly, Neither })
        {
            data.Add("contact", contact, new { fullname = "Test" });
            var membership = data.Add("smp_membership", new { smp_name = "Membership", smp_contactid = contact });
            _orders.Add(contact, data.Add("smp_order", new { smp_name = "Order", smp_membershipid = membership, smp_state = 1 }));
        }

        var siteRoles = site.Website;
        var memberRole = siteRoles.Role("Member");
        _seniorRole = siteRoles.Role("Senior Member");
        _childRole = siteRoles.Role("Child only");
        siteRoles.Assign(Member, memberRole).Assign(Senior, _seniorRole).Assign(ChildOnly, _childRole);
        _parent = siteRoles.Permission("membership", "smp_membership", Scope.Contact, Rights.Read, [memberRole, _seniorRole], "smp_contact_membership");
        _child = siteRoles.Permission("order", "smp_order", Scope.Parent, Rights.Read | Rights.Write, [memberRole, _childRole], "smp_membership_order", _parent);
    }

    private Task<Product> StartAsync(bool owner, bool requireChild = false) => Product.StartAsync(postgres, p =>
    {
        var access = owner ? Rule.Owner() : Rule.Baseline();
        p.Job<RowInput, None>("approve").OnRecord("smp_order", input => input.Id, Privilege.Write).Writes("smp_state")
            .Allow(Rule.Baseline()).MaxDecisionAge(TimeSpan.Zero).StartableByPages()
            .Watch(access).Cancel(access).Input<Note>("decision", access)
            .Handle(async (context, _, token) =>
            {
                var decision = await context.WaitForAsync<Note>("decision", TimeSpan.FromHours(1), token);
                if (decision.Value.Text == "hold")
                {
                    _running.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }

                await context.StepAsync("approve", (_, stop) => context.Record.UpdateAsync(new { smp_state = 2 }, stop), token);
                return None.Value;
            });
    }, new ProductOptions
    {
        Prepare = Prepare,
        Settings = requireChild
            ? new Dictionary<string, string?> { ["Portaqor:Sites:customers:RequireChildPermissionRoles"] = "true" }
            : new Dictionary<string, string?>(),
        Services = services => services.AddSingleton(new EngineTimes { CheckAccessEvery = TimeSpan.FromSeconds(1), AccessAge = TimeSpan.FromSeconds(0.5) }),
    });

    private static Task<PageAnswer> PostAsync(Product host, Guid contact, string path, object input) =>
        new PageCall(host.Url, host.Site.Name, host.Site.Portal.Url, host.Site.Portal.Token(contact), $"jobs/{path}", input).SendAsync();

    private static async Task<PageAnswer> WatchAsync(Product host, Guid contact, Guid job)
    {
        using var client = host.Client(contact);
        return await PageAnswer.ReadAsync(await client.GetAsync(new Uri($"/v1/{host.Site.Name}/jobs/{job}", UriKind.Relative), TestContext.Current.CancellationToken));
    }

    private static Task<PageAnswer> AnswerAsync(Product host, Guid contact, Guid job, string text) =>
        PostAsync(host, contact, $"{job}/input", new { name = "decision", value = new Note(text) });

    private static Task StateAsync(TestDatabase db, Guid id, string expected) => Eventually.PassesAsync(async () =>
        Assert.Equal(expected, await db.ScalarAsync("SELECT state FROM portaqor.job WHERE id = $1", new NpgsqlParameter<Guid> { TypedValue = id })));

    private async Task<Guid> WaitForDecisionAsync(Product host, TestDatabase db, Guid contact)
    {
        var start = await PostAsync(host, contact, "approve", new RowInput(_orders[contact]));
        Assert.True(start.Status == 202, start.Text);
        var id = start.Json.GetProperty("id").GetGuid();
        await StateAsync(db, id, "waiting");
        var job = await WatchAsync(host, contact, id);
        Assert.Equal(200, job.Status);
        Assert.Equal("decision", job.Json.GetProperty("waitingFor").GetString());
        return id;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_parent_role_allows_only_the_contacts_own_orders_until_it_is_removed(bool owner)
    {
        await using var host = await StartAsync(owner);
        using var db = new TestDatabase(host.Database);
        foreach (var contact in new[] { ChildOnly, Neither })
            Assert.Equal("403 denied", (await PostAsync(host, contact, "approve", new RowInput(_orders[contact]))).Outcome);
        Assert.Equal("403 denied", (await PostAsync(host, Senior, "approve", new RowInput(_orders[Member]))).Outcome);

        foreach (var level in new[] { _parent, _child })
        {
            host.Site.Website.SetActive(level, false);
            Assert.Equal("403 denied", (await PostAsync(host, Member, "approve", new RowInput(_orders[Member]))).Outcome);
            host.Site.Website.SetActive(level, true);
        }

        Assert.Equal(0L, await db.ScalarAsync("SELECT count(*) FROM portaqor.job"));
        foreach (var contact in new[] { Member, Senior })
        {
            var id = await WaitForDecisionAsync(host, db, contact);
            Assert.Equal(202, (await AnswerAsync(host, contact, id, "yes")).Status);
            await StateAsync(db, id, "succeeded");
            Assert.Equal(2, host.Dataverse.Find("smp_order", _orders[contact])!["smp_state"]);
        }

        var waiting = await WaitForDecisionAsync(host, db, Senior);
        Assert.Equal("403 denied", (await WatchAsync(host, Member, waiting)).Outcome);
        host.Site.Website.Unassign(Senior, _seniorRole);
        Assert.Equal("403 denied", (await WatchAsync(host, Senior, waiting)).Outcome);
        Assert.Equal("403 denied", (await AnswerAsync(host, Senior, waiting, "yes")).Outcome);
        Assert.Equal("403 denied", (await PostAsync(host, Senior, $"{waiting}/cancel", new { })).Outcome);
        await StateAsync(db, waiting, "waiting");
        host.Site.Website.Assign(Senior, _seniorRole);
        Assert.Equal(202, (await PostAsync(host, Senior, $"{waiting}/cancel", new { })).Status);
        await StateAsync(db, waiting, "cancelled");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_worker_stops_a_resumed_job_after_a_required_role_is_revoked(bool requireChild)
    {
        await using var host = await StartAsync(owner: true, requireChild);
        using var db = new TestDatabase(host.Database);
        if (requireChild)
        {
            Assert.Equal("403 denied", (await PostAsync(host, Senior, "approve", new RowInput(_orders[Senior]))).Outcome);
            host.Site.Website.Assign(Senior, _childRole);
        }

        var id = await WaitForDecisionAsync(host, db, Senior);
        Assert.Equal(202, (await AnswerAsync(host, Senior, id, "hold")).Status);
        await _running.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        host.Site.Website.Unassign(Senior, requireChild ? _childRole : _seniorRole);
        await StateAsync(db, id, "denied");
        Assert.Equal(1, host.Dataverse.Find("smp_order", _orders[Senior])!["smp_state"]);
        Assert.Equal("403 denied", (await WatchAsync(host, Senior, id)).Outcome);
    }
}
