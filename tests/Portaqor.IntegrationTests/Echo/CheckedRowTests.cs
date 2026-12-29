using Portaqor.IntegrationTests.PageCalls;
using Portaqor.IntegrationTests.Storage;
using Portaqor.TestKit;
using Reference = Portaqor.Testing.Reference;

namespace Portaqor.IntegrationTests.Echo;

/// <summary>The row that a call was checked for opens no scope with another rule to a contact or visitor.</summary>
public sealed class CheckedRowTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = new("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid Boss = new("a0000000-0000-0000-0000-000000000002");
    private static readonly Guid Case = new("c0000000-0000-0000-0000-000000000001");

    public sealed record Ask(Guid CaseId, string Do);

    public sealed record Lookup(string Number, string Do);

    public sealed record Note(string Text);

    public sealed record Notes(IReadOnlyList<string> Items);

    public sealed class ByNumber : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) =>
            Task.FromResult(question.Input is Lookup { Number: "CAS-1" } ? AccessAnswer.AllowOnly(Case) : AccessAnswer.Deny("No."));
    }

    private static async Task<Notes> UseAsync(PortaqorContext context, Guid id, string scope, string what, CancellationToken ct)
    {
        var state = scope == "case-internal" ? "internal-note" : "typing";
        switch (what)
        {
            case "set": await context.State.SetAsync(state, id, "entry", new Note("written"), ct); break;
            case "try": await context.State.TrySetAsync(state, id, "other", new Note("tried"), ct); break;
            case "remove": await context.State.RemoveAsync(state, id, "entry", ct); break;
            case "send": await context.Live.SendAsync(scope, id, new Note("sent"), ct); break;
            default: return new Notes([.. (await context.State.GetAsync<Note>(state, id, ct)).Values.Select(note => note.Text)]);
        }

        return new Notes([]);
    }

    private static void Register(PortaqorBuilder p)
    {
        // Internal notes of a case: only a case manager.
        p.Scope("case-internal").OnRecord("smp_case").Allow(Rule.All(Rule.Roles("Case manager"), Rule.Baseline()));
        p.State<Note>("internal-note", "case-internal", expiresAfter: TimeSpan.FromMinutes(5));
        p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
        p.State<Note>("typing", "case", expiresAfter: TimeSpan.FromMinutes(5));
        p.Message<Note>("note", "case-internal", "case");

        p.Operation<Ask, Notes>("case.internal").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline())
            .Handle((context, input, ct) => UseAsync(context, input.CaseId, "case-internal", input.Do, ct));
        p.Operation<Ask, Notes>("case.typing").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline())
            .Handle((context, input, ct) => UseAsync(context, input.CaseId, "case", input.Do, ct));
        p.Operation<Lookup, Notes>("case.lookup").OnRecord("smp_case", Privilege.Read).Allow(Rule.Custom<ByNumber>())
            .Public(new PublicLimits(BodyKb: 4, Seconds: 10, PerAddressPerMinute: 100, PerReferencePerHour: 100), input => input.Number)
            .Handle((context, input, ct) => UseAsync(context, Case, "case", input.Do, ct));
    }

    private static void Prepare(ProductSite site)
    {
        var d = site.Dataverse;
        d.Table("smp_Case", t => t.Lookup("smp_ContactId", "contact", "smp_contact_smp_case"), name: "smp_Name");
        d.Add("contact", Ada, new { fullname = "Ada" });
        d.Add("contact", Boss, new { fullname = "Boss" });
        d.Add("smp_case", Case, new { smp_name = "C1", smp_contactid = new Reference("contact", Ada) });
        var manager = site.Website.Role("Case manager");
        site.Website.Permission("Own cases", "smp_case", Scope.Contact, Rights.Read, [site.Website.AuthenticatedUsers], "smp_contact_smp_case");
        site.Website.Permission("All cases", "smp_case", Scope.Global, Rights.Read, [manager]);
        site.Website.Assign(Boss, manager);
    }

    [Fact]
    public async Task A_scope_with_another_rule_than_the_call_asks_its_own_rule_for_the_checked_row()
    {
        await using var product = await Product.StartAsync(postgres, Register, new ProductOptions { Prepare = Prepare });
        await EchoWorld.IsReadingAsync(product);
        var portal = product.Site.Portal;

        async Task<(int Status, string Text)> Run(Guid? contact, string operation, object input)
        {
            var answer = await new PageCall(product.Url, "customers", portal.Url, contact is { } id ? portal.Token(id) : null, $"operations/{operation}", input)
            {
                Key = PageCall.NewKey(),
            }.SendAsync();
            return ((int)answer.Status, answer.Text);
        }

        Assert.Equal(200, (await Run(Boss, "case.internal", new Ask(Case, "set"))).Status);
        foreach (var what in new[] { "get", "set", "try", "remove", "send" })
            Assert.Equal((what, 403), (what, (await Run(Ada, "case.internal", new Ask(Case, what))).Status));
        var read = await Run(Boss, "case.internal", new Ask(Case, "get"));
        Assert.Equal((200, """{"items":["written"]}"""), read);

        // The rule of the scope of the operation itself, and a visitor, who never passes it.
        Assert.Equal(200, (await Run(Ada, "case.typing", new Ask(Case, "set"))).Status);
        foreach (var what in new[] { "get", "set", "try", "remove", "send" })
            Assert.Equal((what, 403), (what, (await Run(null, "case.lookup", new Lookup("CAS-1", what))).Status));
    }
}
