using Microsoft.Extensions.DependencyInjection;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.IntegrationTests.PageCalls;
using Portaqor.TestKit;
using Portaqor.Threshold;
using static Portaqor.IntegrationTests.PageCalls.CaseWorld;

namespace Portaqor.IntegrationTests.Threshold;

public sealed class AdviceTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Only_a_validated_contact_reaches_the_evaluator_and_only_an_explicit_grant_reaches_the_handler()
    {
        var evaluator = new Evaluator();
        var calls = 0;
        var review = Rule.Advised<Evaluator>(Rule.Baseline());
        await using var product = await Product.StartAsync(postgres, p =>
        {
            Register("automatic", Rule.Baseline());
            Register("advised", review);
            Register("mixed", Rule.All(review, Rule.Baseline()));
            Register("independent", Rule.Custom<Evaluator>());

            void Register(string operation, Rule rule) =>
                p.Operation<CaseInput, Title>(operation).OnRecord("smp_case", input => input.CaseId, Privilege.Read)
                    .Allow(rule).Reads("smp_title").ReadOnly().Handle((context, _, cancel) =>
                    {
                        Interlocked.Increment(ref calls);
                        return context.Record.ReadAsync<Title>(cancel);
                    });
        }, new ProductOptions { Prepare = new CaseWorld().Prepare, Services = services => services.AddSingleton(evaluator) });
        var portal = product.Site.Portal;
        var token = portal.Token(Ada);
        var other = product.Dataverse.Add("smp_case", new { smp_title = "Other" });
        var request = new PageCall(product.Url, product.Site.Name, portal.Url, token, "operations/advised", new CaseInput(other));
        var expired = portal.HostileTokens(new PortalContact(Ada)).Single(value => value.Name == "expired").Text;
        foreach (var invalid in new[] { null, "invalid", expired })
            Assert.Equal("401 sign_in", (await (request with { Token = invalid }).SendAsync()).Outcome);
        Assert.Equal("403 denied", (await (request with { Token = portal.Token(Guid.CreateVersion7()) }).SendAsync()).Outcome);
        Assert.Equal("403 denied", (await (request with { Path = "operations/automatic" }).SendAsync()).Outcome);
        Assert.Empty(evaluator.Asked);

        evaluator.Gives(AccessAnswer.Deny("Private decision"));
        var refused = await request.SendAsync();
        Assert.Equal("403 denied", refused.Outcome);
        Assert.DoesNotContain("Private decision", refused.Text, StringComparison.Ordinal);
        var question = Assert.Single(evaluator.Asked);
        Assert.Equal(new Originator(OriginatorKind.Contact, Ada), question.Originator);
        Assert.Equal((other, "smp_case", "customers"), (question.RecordId, question.Table, question.Site.Name));
        Assert.Contains("Agent", question.WebRoles);
        Assert.Equal(AdviceOutcome.InsufficientRights, question.Advice!.Outcome);
        Assert.Equal(Privilege.Read, question.Advice.MissingPrivilege);
        Assert.NotNull(question.Advice.Reason);

        evaluator.Gives(AccessAnswer.FollowRule());
        Assert.Equal("403 denied", (await request.SendAsync()).Outcome);
        Assert.Equal("403 denied", (await (request with { Path = "operations/independent" }).SendAsync()).Outcome);
        evaluator.Gives(AccessAnswer.AllowOnly(other));
        Assert.Equal("403 denied", (await (request with { Path = "operations/mixed" }).SendAsync()).Outcome);
        Assert.Equal("403 denied", (await (request with { Input = new CaseInput(Case) }).SendAsync()).Outcome);
        Assert.Equal(0, calls);
        var allowed = await request.SendAsync();
        Assert.Equal("200", allowed.Outcome);
        Assert.Contains("Other", allowed.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("InsufficientRights", allowed.Text, StringComparison.Ordinal);
        Assert.Equal("200", (await (request with { Path = "operations/independent" }).SendAsync()).Outcome);
        Assert.Null(evaluator.Asked[^1].Advice);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task An_independent_grant_can_change_one_inaccessible_case_and_is_checked_again_at_the_write()
    {
        var evaluator = new Evaluator();
        await using var product = await Product.StartAsync(postgres, p =>
        {
            Register("automatic", Rule.Baseline());
            Register("review", Rule.Custom<Evaluator>());

            void Register(string operation, Rule rule) =>
                p.Operation<CaseInput, None>(operation).OnRecord("smp_case", input => input.CaseId, Privilege.Write)
                    .Allow(rule).Writes("smp_note").Handle(async (context, _, cancel) =>
                    {
                        await context.Record.UpdateAsync(new { smp_note = "Reviewed" }, cancel);
                        return None.Value;
                    });
        }, new ProductOptions { Prepare = new CaseWorld().Prepare, Services = services => services.AddSingleton(evaluator) });
        var portal = product.Site.Portal;
        var other = product.Dataverse.Add("smp_case", new { smp_title = "Other" });
        var request = new PageCall(product.Url, product.Site.Name, portal.Url, portal.Token(Ada), "operations/review", new CaseInput(other));
        Assert.Equal("401 sign_in", (await (request with { Token = "invalid" }).SendAsync()).Outcome);
        Assert.Equal("403 denied", (await (request with { Token = portal.Token(Guid.CreateVersion7()) }).SendAsync()).Outcome);
        Assert.Equal("403 denied", (await (request with { Path = "operations/automatic" }).SendAsync()).Outcome);
        Assert.Empty(evaluator.Asked);

        evaluator.Answer = (_, _) => Task.FromResult(evaluator.Asked.Count == 1 ? AccessAnswer.AllowOnly(other) : AccessAnswer.Deny("Revoked"));
        Assert.Equal("403 denied", (await request.SendAsync()).Outcome);
        Assert.Equal(2, evaluator.Asked.Count);
        Assert.All(evaluator.Asked, question =>
        {
            Assert.Null(question.Advice);
            Assert.Equal((Ada, "customers", "smp_case", other, Privilege.Write),
                (question.Originator.ContactId, question.Site.Name, question.Table, question.RecordId, question.Privilege));
        });
        evaluator.Gives(AccessAnswer.AllowOnly(other));
        // Even a case the portal would allow needs an explicit grant from this operation.
        Assert.Equal("403 denied", (await (request with { Input = new CaseInput(Case) }).SendAsync()).Outcome);
        Assert.Equal(0, WritesOf(product.Dataverse));
        Assert.Equal("200", (await request.SendAsync()).Outcome);
        Assert.Equal(1, WritesOf(product.Dataverse));
        Assert.Equal("Reviewed", product.Dataverse.Find("smp_case", other)!["smp_note"]);
    }

    [Fact]
    public async Task An_empty_list_grant_allows_a_page_but_cannot_queue_a_job()
    {
        var evaluator = new Evaluator();
        await using var product = await Product.StartAsync(postgres, p =>
        {
            var rule = Rule.Custom<Evaluator>();
            p.Operation<None, None>("list").OnList("smp_case").Allow(rule).ReadOnly()
                .Handle((_, _, _) => Task.FromResult(None.Value));
            p.Job<None, None>("report").OnList("smp_case").Allow(rule).StartableByPages()
                .Handle((_, _, _) => Task.FromResult(None.Value));
            p.Operation<None, None>("queue").WithoutRecord("Start a report").Allow(Rule.SignedIn())
                .Handle(async (context, _, cancel) =>
                {
                    await context.Jobs.StartAsync("report", None.Value, cancel);
                    return None.Value;
                });
        }, new ProductOptions { Prepare = new CaseWorld().Prepare, Services = services => services.AddSingleton(evaluator) });

        var portal = product.Site.Portal;
        var request = new PageCall(product.Url, product.Site.Name, portal.Url, portal.Token(Ada), "operations/list", None.Value);
        evaluator.Gives(AccessAnswer.AllowOnly());
        Assert.Equal("200", (await request.SendAsync()).Outcome);
        var direct = request with { Path = "jobs/report" };
        var nested = request with { Path = "operations/queue" };
        Assert.Equal("403 denied", (await direct.SendAsync()).Outcome);
        Assert.Equal("403 denied", (await nested.SendAsync()).Outcome);
        evaluator.Gives(AccessAnswer.AllowOnly(Case));
        Assert.Equal(202, (await direct.SendAsync()).Status);
        Assert.Equal("200", (await nested.SendAsync()).Outcome);
    }

    [Fact]
    public async Task Advice_names_the_first_missing_right_and_following_it_preserves_row_filters()
    {
        var evaluator = new Evaluator();
        evaluator.Gives(AccessAnswer.FollowRule());
        await using var world = await AccessWorld.StartAsync(settings: PathTests.Settings("mine", "read", "smp_case via smp_contactid"),
            services: services => services.AddSingleton(evaluator));
        var role = world.Site.Role("Agent");
        world.Site.Permission("own", "smp_case", Scope.Contact, Rights.Read, [role], "smp_contact_smp_case");
        var contact = world.Contact(null, null, role);
        var mine = world.Dataverse.Add("smp_case", new { smp_title = "mine", smp_contactid = contact });
        var other = world.Dataverse.Add("smp_case", new { smp_title = "other" });
        foreach (var rule in new[] { Rule.Advised<Evaluator>(Rule.Baseline()), Rule.Advised<Evaluator>(Rule.Path("mine")) })
        {
            Assert.True(await world.MayAsync(Privilege.Read, contact, mine, rule));
            Assert.Equal(AdviceOutcome.Allowed, evaluator.Asked[^1].Advice!.Outcome);
            var count = evaluator.Asked.Count;
            Assert.False(await world.MayAsync(Privilege.Read | Privilege.Write, contact, mine, rule));
            Assert.Equal(count + 1, evaluator.Asked.Count);
            Assert.Equal(Privilege.Write, evaluator.Asked[^1].Advice!.MissingPrivilege);
            Assert.False(await world.MayAsync(Privilege.Read, contact, other, rule));
            var foreign = evaluator.Asked[^1].Advice;
            Assert.False(await world.MayAsync(Privilege.Read, contact, Guid.CreateVersion7(), rule));
            Assert.Equal(foreign, evaluator.Asked[^1].Advice);
            Assert.Equal([mine], await world.ListAsync(contact, rule));
            Assert.Equal(AdviceOutcome.Conditional, evaluator.Asked[^1].Advice!.Outcome);
        }

        var advised = Rule.Advised<Evaluator>(Rule.Baseline());
        Assert.Empty((await world.ListAsync(world.Contact(), advised))!);
        Assert.Equal(AdviceOutcome.InsufficientRights, evaluator.Asked[^1].Advice!.Outcome);
        evaluator.Gives(AccessAnswer.Allow());
        Assert.Null(await world.ListAsync(contact, advised));
        evaluator.Gives(AccessAnswer.AllowOnly(other));
        Assert.Equal([other], await world.ListAsync(contact, advised));
        Assert.Empty((await world.ListAsync(contact, Rule.All(advised, Rule.Baseline())))!);
        evaluator.Answer = (_, _) => throw new PortaqorException(ErrorCode.Unavailable, "Away");
        Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<PortaqorException>(() => world.MayAsync(Privilege.Read, contact, mine, advised))).Code);
    }

    [Fact]
    public async Task An_unsupported_check_cannot_be_overridden()
    {
        var evaluator = new Evaluator();
        evaluator.Gives(AccessAnswer.Allow());
        await using var world = await AccessWorld.StartAsync(portals: [new PortalPlan("customers"), new PortalPlan("wrong", Model: "Enhanced")],
            services: services => services.AddSingleton(evaluator));
        var role = world.Site.Role("Agent");
        world.Site.Role("AGENT");
        world.Site.Permission("broken", "smp_case", Scope.Contact, Rights.Read, [role], "missing_link");
        var contact = world.Contact(null, null, role);
        var row = world.Dataverse.Add("smp_case", new { smp_title = "case" });
        var advised = Rule.Advised<Evaluator>(Rule.Baseline());
        Assert.False(await world.MayAsync(Privilege.Read, contact, row, advised));
        Assert.False(await world.MayAsync(Privilege.Read, contact, row, advised, site: "wrong"));
        Assert.False(await world.MayAsync(Privilege.Read, contact, row, Rule.Advised<Evaluator>(Rule.Path("unknown"))));
        Assert.False(await world.MayAsync(Privilege.Read, contact, row, Rule.Advised<Evaluator>(Rule.Roles("Agent"))));
        Assert.False(await world.MayAsync(Privilege.Read, null, row, advised));
        Assert.Empty(evaluator.Asked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unreadable_active_role_is_not_a_missing_right(bool baseline)
    {
        var evaluator = new Evaluator();
        evaluator.Gives(AccessAnswer.Allow());
        await using var world = await AccessWorld.StartAsync(portals: [new PortalPlan("customers", DataModel.Enhanced)],
            services: services => services.AddSingleton(evaluator));
        var role = world.Site.Role("Agent");
        world.Site.Permission("cases", "smp_case", Scope.Global, Rights.Read, [role]);
        var contact = world.Contact(null, null, role);
        var row = world.Dataverse.Add("smp_case", new { smp_title = "case" });
        var rule = Rule.Advised<Evaluator>(baseline ? Rule.Baseline() : Rule.Roles("Agent"));
        world.Dataverse.Update("powerpagecomponent", role, new { content = """{"authenticatedusersrole":"unknown"}""" });
        Assert.False(await world.MayAsync(Privilege.Read, contact, row, rule));
        Assert.Empty(evaluator.Asked);

        // An unrelated role can still be checked, and a known inactive role grants nothing.
        var unrelated = Rule.Advised<Evaluator>(Rule.Roles("Reviewer"));
        Assert.True(await world.MayAsync(Privilege.Read, contact, row, unrelated));
        Assert.Equal(AdviceOutcome.InsufficientRights, Assert.Single(evaluator.Asked).Advice!.Outcome);
        evaluator.Asked.Clear();
        world.Dataverse.Update("powerpagecomponent", role, new { statecode = 1 });
        world.Get<AccessFacts>().ClearAll();
        Assert.True(await world.MayAsync(Privilege.Read, contact, row, rule));
        Assert.Equal(AdviceOutcome.InsufficientRights, Assert.Single(evaluator.Asked).Advice!.Outcome);
        evaluator.Asked.Clear();

        world.Dataverse.Update("powerpagecomponent", role, new { statecode = 0, content = """{"authenticatedusersrole":false}""" });
        world.Get<AccessFacts>().ClearAll();
        Assert.True(await world.MayAsync(Privilege.Read, contact, row, rule));
        Assert.Equal(AdviceOutcome.Allowed, Assert.Single(evaluator.Asked).Advice!.Outcome);
    }

    [Fact]
    public async Task A_write_rechecks_the_new_values_and_cannot_silently_move_a_row_outside_the_filter()
    {
        var evaluator = new Evaluator();
        evaluator.Gives(AccessAnswer.FollowRule());
        await using var world = await AccessWorld.StartAsync(services: services => services.AddSingleton(evaluator));
        var role = world.Site.Role("Agent");
        world.Site.Permission("own", "smp_case", Scope.Contact, Rights.All, [role], "smp_contact_smp_case");
        var owner = world.Contact(null, null, role);
        var other = world.Contact();
        var mine = world.Dataverse.Add("smp_case", new { smp_title = "mine", smp_contactid = owner });
        var advised = Rule.Advised<Evaluator>(Rule.Baseline());
        var rules = Ask.Rules(advised, Privilege.Write, lookups: [Ask.Link("smp_contactid", "contact", Rule.SignedIn())], changesAccess: ["smp_contactid"]);
        Assert.Equal(ErrorCode.Denied, (await world.UpdateAsync(rules, owner, mine, new { smp_contactid = other }))?.Code);
        Assert.Equal(AdviceOutcome.Conditional, evaluator.Asked[^1].Advice!.Outcome);
        Assert.Equal(new RowReference("contact", other), evaluator.Asked[^1].Changes!["smp_contactid"]);
        Assert.True(await world.MayAsync(Privilege.Read, owner, mine));
    }

    [Fact]
    public async Task Scope_rechecks_include_the_key_and_current_roles()
    {
        var evaluator = new Evaluator();
        evaluator.Gives(AccessAnswer.FollowRule());
        await using var world = await AccessWorld.StartAsync(
            p => p.Scope("room").WithoutRecord("Staff chat").Allow(Rule.Advised<Evaluator>(Rule.Roles("Agent"))),
            services: services => services.AddSingleton(evaluator));
        var role = world.Site.Role("Agent");
        var contact = world.Contact(null, null, role);
        var scope = world.Get<Registrations>().Scopes["room"];
        var call = world.Call(null, contact, null, kind: CallKind.Stream);
        async Task<ScopeAnswer> CheckAsync() => Assert.Single(await world.Access.DecideScopesAsync(call, [(scope, new ScopeKey("north"))], TimeSpan.Zero, null, AccessWorld.Token));
        Assert.Equal(ScopeAnswer.Allowed, await CheckAsync());
        Assert.Equal("north", evaluator.Asked[^1].ScopeKey);
        Assert.Equal(AdviceOutcome.Allowed, evaluator.Asked[^1].Advice!.Outcome);
        world.Site.Unassign(contact, role);
        world.Get<AccessFacts>().ClearAll();
        Assert.Equal(ScopeAnswer.Refused, await CheckAsync());
        Assert.Equal(AdviceOutcome.InsufficientRights, evaluator.Asked[^1].Advice!.Outcome);
        Assert.DoesNotContain("Agent", evaluator.Asked[^1].WebRoles);
    }

    private sealed record Title(string Smp_Title);
}
