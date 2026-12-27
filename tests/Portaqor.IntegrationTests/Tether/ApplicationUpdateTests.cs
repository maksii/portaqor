using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Threshold;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Tether;

/// <summary>A portal can request a review. Only the server chooses the internal case to flag.</summary>
public sealed class ApplicationUpdateTests(PostgresFixture postgres)
{
    public sealed record Review(Guid Id);

    public sealed class ReviewModule : IPortaqorModule
    {
        public void Register(PortaqorBuilder p)
        {
            Register("case.review", Rule.Baseline());
            Register("case.request", Rule.Custom<Owner>());

            void Register(string name, Rule rule) =>
                p.Operation<Review, None>(name).OnRecord("smp_case", input => input.Id, Privilege.Read)
                    .Allow(rule).Reads("smp_parentcaseid").RequireAudit()
                    .Handle(async (context, _, stop) =>
                    {
                        var row = await context.Record.ReadAsync<Row>(stop);
                        if (row.Get<Guid?>("smp_parentcaseid") is not { } parent)
                            throw new PortaqorException(ErrorCode.Denied, "This case has no internal parent.");
                        await context.AsApplication("request review of the linked internal case")
                            .UpdateAsync("smp_case", parent, new { smp_urgent = true }, stop);
                        return None.Value;
                    });
        }
    }

    public sealed class Owner : IAccessEvaluator
    {
        public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
        {
            var id = question.RecordId!.Value;
            var row = await question.AsApplication("check case ownership").ReadAsync("smp_case", id, ["smp_contactid"], cancellationToken);
            return row?.Get<Guid?>("smp_contactid") is { } owner && owner == question.Originator.ContactId
                ? AccessAnswer.AllowOnly(id) : AccessAnswer.Deny("Not the case owner.");
        }
    }

    public sealed class PrematureUpdate : IAccessEvaluator
    {
        public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
        {
            await question.AsApplication("attempt a premature update")
                .UpdateAsync("smp_case", question.RecordId!.Value, new { smp_urgent = true }, cancellationToken);
            return AccessAnswer.Deny("No access.");
        }
    }

    [Fact]
    public async Task An_evaluator_cannot_change_a_case_before_denying_the_request()
    {
        await using var world = await AccessWorld.StartAsync(p =>
            p.Operation<Review, None>("case.review").OnRecord("smp_case", input => input.Id, Privilege.Read)
                .Allow(Rule.Custom<PrematureUpdate>()).Handle((_, _, _) => throw new NotSupportedException()));
        var id = world.Dataverse.Add("smp_case", new { smp_urgent = false });

        var (call, decision) = await world.DecideAsync("case.review", world.Contact(), new Review(id));
        Assert.False(decision.IsAllowed);
        Assert.Contains("attempt a premature update", world.Logs.ToString(), StringComparison.Ordinal);
        Assert.Equal(false, world.Dataverse.Find("smp_case", id)!["smp_urgent"]);
        Assert.False(call.Effects.Possible);
    }

    [Theory]
    [InlineData("case.review", true)]
    [InlineData("case.request", false)]
    public async Task Only_the_owner_can_flag_the_server_chosen_parent_once(string operation, bool portalPermission)
    {
        var contact = Guid.NewGuid();
        await using var product = await Product.StartAsync(postgres, p => p.Add<ReviewModule>(), new ProductOptions
        {
            Prepare = site =>
            {
                site.Dataverse.Table("smp_Case", t => t.Boolean("smp_Urgent")
                    .Lookup("smp_ContactId", "contact", "smp_contact_smp_case")
                    .Lookup("smp_ParentCaseId", "smp_case", "smp_case_parent"), name: "smp_Title");
                site.Dataverse.Add("contact", contact, new { lastname = "Owner" });
                var role = site.Website.Role("Customer");
                site.Website.Permission("own", "smp_case", Scope.Contact, Rights.Read, [role], "smp_contact_smp_case");
                if (portalPermission) site.Website.Assign(contact, role);
            },
        });
        var db = product.Dataverse;
        var parent = db.Add("smp_case", new { smp_title = "Internal", smp_urgent = false });
        var own = db.Add("smp_case", new { smp_title = "Mine", smp_contactid = contact, smp_parentcaseid = parent });
        var other = db.Add("smp_case", new { smp_title = "Other", smp_parentcaseid = parent });
        var portal = product.Site.Portal;
        var request = new PageCall(product.Url, product.Site.Name, portal.Url, portal.Token(contact), $"operations/{operation}", new Review(own));
        Assert.Equal("401 sign_in", (await (request with { Token = null }).SendAsync()).Outcome);
        Assert.Equal("403 denied", (await (request with { Input = new Review(other) }).SendAsync()).Outcome);
        Assert.Equal("403 denied", (await (request with { Input = new Review(parent) }).SendAsync()).Outcome);
        Assert.Equal("400 invalid", (await (request with { Input = new { id = own, parentId = other } }).SendAsync()).Outcome);
        if (!portalPermission) Assert.Equal("403 denied", (await (request with { Path = "operations/case.review" }).SendAsync()).Outcome);
        Assert.Equal(0, CaseWorld.WritesOf(db));

        var allowed = request with { Key = PageCall.NewKey() };
        Assert.Equal("200", (await allowed.SendAsync()).Outcome);
        Assert.Equal("200", (await allowed.SendAsync()).Outcome);
        Assert.Equal(1, CaseWorld.WritesOf(db));
        Assert.Equal(true, db.Find("smp_case", parent)!["smp_urgent"]);
        Assert.Contains("request review of the linked internal case", product.Logs.ToString(), StringComparison.Ordinal);
    }
}
