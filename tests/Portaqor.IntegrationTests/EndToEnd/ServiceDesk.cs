using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Portaqor.IntegrationTests.EndToEnd;

/// <summary>
/// A consumer of Portaqor: the service desk of the invented company in <c>samples/environment</c>. It has everything that the pages of that sample expect, and
/// talks to an ERP system and to Dataverse in both directions. It uses only the public API, as every consumer does.
/// </summary>
/// <remarks>The tests compile it, and the program JobHost does too, so that a test can kill an instance.</remarks>
public static class ServiceDesk
{
    /// <summary>Orders that one step of an import writes.</summary>
    public const int BatchSize = 10;

    /// <param name="p">The builder.</param>
    /// <param name="sites">Its portals on one Dataverse, for the work that needs no page.</param>
    public static void Register(PortaqorBuilder p, params string[] sites)
    {
        p.AdditionalInformation("page", maxLength: 200, pattern: "/[a-z0-9/-]*");
        p.StampOriginator("smp_case", onCreate: "smp_requestedbyid", onUpdate: "smp_lastchangedbyid");
        p.Service("erp", ServiceSignIn.ApiKey("x-api-key"));
        p.Webhook<CaseChanged>("case.changed");
        AddCases(p);
        AddConversation(p);
        AddPublicStatus(p);
        AddOrders(p);
        AddSystems(p, sites);
    }

    private static void AddCases(PortaqorBuilder p)
    {
        p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
        p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(5, ".txt", ".pdf", ".png");

        p.Operation<CaseSearch, Page<CaseLine>>("case.list").OnList("smp_case").Allow(Rule.Baseline()).Reads("smp_number", "smp_title", "statuscode").ReadOnly()
            .Handle((context, input, cancel) =>
            {
                var query = FetchQuery.From("smp_case").Select("smp_number", "smp_title", "statuscode").OrderBy("smp_number");
                if (input.Search.Length > 0) query = query.Where("smp_title", Comparison.Contains, input.Search);
                return context.List.QueryAsync<CaseLine>(query, new PageRequest(input.Page, 25), cancel);
            });

        p.Operation<CaseId, CaseDetail>("case.read").OnRecord("smp_case", input => input.Id, Privilege.Read).Allow(Rule.Baseline())
            .Reads("smp_number", "smp_title", "smp_description", "statuscode").ReadOnly()
            .Handle((context, _, cancel) => context.Record.ReadAsync<CaseDetail>(cancel));

        // The new case belongs to the contact. Someone with a role could also create it for the account, so the handler says which one is meant.
        p.Operation<NewCase, Created>("case.create").OnCreate("smp_case").Allow(Rule.Baseline()).Writes("smp_number", "smp_title", "smp_description")
            .Lookup("smp_contactid", "contact").ChangesAccess("smp_contactid")
            .Handle(async (context, input, cancel) => new Created(await context.NewRecords.CreateAsync(
                new { smp_number = $"W-{context.Reference}", smp_title = input.Title, smp_description = input.Description, smp_contactid = context.Originator.ContactId }, cancel)));

        p.Operation<CaseChange, None>("case.update").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline())
            .Writes("smp_title", "smp_description").ExpectsVersion(input => input.Version)
            .Handle(async (context, input, cancel) =>
            {
                await context.Record.UpdateAsync(new { smp_title = input.Title, smp_description = input.Description }, cancel);
                await context.Live.ChangedAsync("case", input.CaseId, cancel);
                await context.Webhooks.SendAsync(new CaseChanged(input.CaseId), cancel);
                return None.Value;
            });

        p.Operation<CaseTag, None>("case.tag").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline()).Links("smp_case_smp_tag", "smp_tag")
            .Handle(async (context, input, cancel) =>
            {
                await context.Record.LinkAsync("smp_case_smp_tag", input.TagId, cancel);
                return None.Value;
            });

        p.Operation<CaseKey, None>("case.delete").OnRecord("smp_case", input => input.CaseId, Privilege.Delete).Allow(Rule.Baseline()).DeletesChildRows()
            .Handle(async (context, input, cancel) =>
            {
                await context.Record.DeleteAsync(cancel);
                await context.Live.ChangedAsync("case", input.CaseId, cancel);
                return None.Value;
            });
    }

    /// <summary>Comments like a chat, and who is typing.</summary>
    private static void AddConversation(PortaqorBuilder p)
    {
        p.Message<CommentAdded>("comment", "case");
        p.State<Typing>("typing", "case", expiresAfter: TimeSpan.FromSeconds(45));

        p.Operation<CaseKey, CommentList>("case.comments").OnList("smp_comment").Allow(Rule.Baseline()).Reads("smp_text", "smp_contactid", "smp_caseid", "createdon")
            .ReadsFrom("contact", "fullname").ReadOnly()
            .Handle(async (context, input, cancel) =>
            {
                var query = FetchQuery.From("smp_comment").Select("smp_text", "smp_contactid").Where("smp_caseid", Comparison.Equal, input.CaseId).OrderBy("createdon");
                var page = await context.List.QueryAsync<CommentRow>(query, new PageRequest(Size: 100), cancel);
                return new CommentList([.. page.Items.Select(row => new Comment(row.Text, row.Author, row.ContactId == context.Originator.ContactId))]);
            });

        p.Operation<NewComment, None>("case.comment").OnCreate("smp_comment").Under("smp_caseid", "smp_case", input => input.CaseId).Allow(Rule.Baseline())
            .Writes("smp_name", "smp_text").Lookup("smp_contactid", "contact")
            .Handle(async (context, input, cancel) =>
            {
                await context.NewRecords.CreateAsync(new { smp_name = context.Reference, smp_text = input.Text, smp_contactid = context.Originator.ContactId }, cancel);
                await context.Live.SendAsync("case", input.CaseId, new CommentAdded(context.Originator.ContactId), cancel);
                return None.Value;
            });

        p.Operation<Presence, TypingList>("case.typing").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline())
            .Handle(async (context, input, cancel) =>
            {
                var me = $"{context.Originator.ContactId:N}";
                if (input.IsTyping is true) await context.State.SetAsync("typing", input.CaseId, me, new Typing(context.Originator.ContactId), cancel);
                if (input.IsTyping is false) await context.State.RemoveAsync("typing", input.CaseId, me, cancel);
                return new TypingList([.. (await context.State.GetAsync<Typing>("typing", input.CaseId, cancel)).Values]);
            });
    }

    /// <summary>For visitors who are not signed in.</summary>
    private static void AddPublicStatus(PortaqorBuilder p)
    {
        var limits = new PublicLimits(BodyKb: 4, Seconds: 10, PerAddressPerMinute: 10, PerReferencePerHour: 5);
        p.Operation<StatusQuestion, CaseStatus>("case.status").OnRecord("smp_case", Privilege.Read).Allow(Rule.Custom<NumberAndPostcode>())
            .Public(limits, input => input.CaseNumber).BotCheck<PersonCheck>(input => input.Captcha).Reads("smp_title", "statuscode").ReadOnly()
            .Handle((context, _, cancel) => context.Record.ReadAsync<CaseStatus>(cancel));

        p.Job<StatusQuestion, CaseStatus>("case.report").OnRecord("smp_case", Privilege.Read).Allow(Rule.Custom<NumberAndPostcode>())
            .Public(limits, input => input.CaseNumber).BotCheck<PersonCheck>(input => input.Captcha).Reads("smp_title", "statuscode").StartableByPages()
            .Handle((context, _, cancel) => context.StepAsync("read", (_, stop) => context.Record.ReadAsync<CaseStatus>(stop), cancel));
    }

    private static void AddOrders(PortaqorBuilder p)
    {
        p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());

        p.Operation<None, Page<AccountLine>>("account.list").OnList("account").Allow(Rule.Baseline()).Reads("name").ReadOnly()
            .Handle((context, _, cancel) => context.List.QueryAsync<AccountLine>(FetchQuery.From("account").Select("name").OrderBy("name"), new PageRequest(Size: 100), cancel));

        p.Operation<OrderKey, Price>("order.price").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline()).Reads("smp_number").ReadOnly()
            .Handle(async (context, _, cancel) =>
            {
                var order = await context.Record.ReadAsync<OrderNumber>(cancel);
                return (await context.Service("erp").GetFromJsonAsync<Price>($"prices/{order.Number}", cancel))!;
            });

        // The one who imports may do it for his account. Somebody else approves it.
        p.Job<OrderImport, ImportResult>("orders.import").OnRecord("account", input => input.AccountId, Privilege.Read)
            .Allow(Rule.All(Rule.Roles("Order Desk"), Rule.Baseline())).AcceptsFile(1, ".csv")
            .Input<Approval>("approval", Rule.Roles("Order Approver")).Watch(Rule.Any(Rule.Owner(), Rule.Roles("Order Approver"))).StartableByPages()
            .Handle<ImportOrders>();

        p.Job<None, Closed>("orders.close").WithoutRecord("Closes the shipped orders of all customers.").Allow(Rule.Systems())
            .Handle(async (context, _, cancel) =>
            {
                var orders = context.AsApplication("close shipped orders");
                var closed = 0;
                await foreach (var order in orders.QueryAllAsync<Row>(FetchQuery.From("smp_order").Where("smp_status", Comparison.Equal, OrderStatus.Shipped), cancel))
                {
                    await orders.UpdateAsync("smp_order", order.Id, new { smp_status = OrderStatus.Closed }, cancel);
                    closed++;
                }

                return new Closed(closed);
            });
    }

    private static void AddSystems(PortaqorBuilder p, string[] sites)
    {
        p.Schedule("close-orders", "0 3 * * *", "Europe/Berlin").OnSites(sites).Starts("orders.close", None.Value);

        // Every change of an order, also when its webhook got lost.
        p.CatchUp("orders", "smp_order").Reads("smp_number").Every("*/15 * * * *").OnSites(sites).Handle(async (context, changes, cancel) =>
        {
            foreach (var id in changes.Changed.Select(row => row.Id).Concat(changes.Deleted)) await context.Live.ChangedAsync("order", id, cancel);
        });

        var dataverse = p.Caller("dataverse", CallerSignIn.ApiKey("x-portaqor-key")).OnSites(sites);
        dataverse.DataverseEvent("case-changed").Handle((context, change, cancel) => context.Live.ChangedAsync("case", change.Row.Id, cancel));
        dataverse.DataverseEvent("order-changed").Handle((context, change, cancel) => context.Live.ChangedAsync("order", change.Row.Id, cancel));
        dataverse.DataverseEvent("comment-changed").Handle(async (context, change, cancel) =>
        {
            var comment = await context.AsApplication("find the case of a comment").ReadAsync("smp_comment", change.Row.Id, ["smp_caseid"], cancel);
            if (comment?.Get<Guid?>("smp_caseid") is { } id) await context.Live.SendAsync("case", id, new CommentAdded(null), cancel);
        });
        foreach (var name in (string[])["roles-changed", "access-changed"])
        {
            dataverse.DataverseEvent(name).Handle(async (context, _, cancel) =>
            {
                foreach (var site in context.Sites) await context.Access.ClearSiteAsync(site.Name, cancel);
            });
        }

        p.Caller("erp", CallerSignIn.StandardWebhooks()).OnSites(sites).Event<OrderShipped>("order.shipped").Handle(async (context, input, cancel) =>
        {
            var id = await context.StepAsync("save", (_, stop) => context.AsApplication("order shipped by the ERP system")
                .UpsertAsync("smp_order", ["smp_number"], new { smp_number = input.Number, smp_status = OrderStatus.Shipped, smp_shippedon = input.On }, stop), cancel);
            await context.Live.ChangedAsync("order", id, cancel);
        });
    }
}

/// <summary>Reads the file, waits for somebody who approves, and writes the orders in steps. The ERP system hears of each step.</summary>
public sealed class ImportOrders : IHandler<RecordJobContext, OrderImport, ImportResult>
{
    public async Task<ImportResult> HandleAsync(RecordJobContext context, OrderImport input, CancellationToken cancellationToken)
    {
        await using var file = await context.File.OpenReadAsync(cancellationToken);
        using var reader = new StreamReader(file);
        var lines = (await reader.ReadToEndAsync(cancellationToken)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var orders = lines.Select(Read).OfType<object>().ToList();
        var rejected = lines.Length - orders.Count;
        if (input.DryRun) return new ImportResult(0, rejected);

        var approval = await context.WaitForAsync<Approval>("approval", TimeSpan.FromHours(20), cancellationToken);
        if (!approval.Value.Accepted) throw new PermanentJobException("The import was not approved.");
        foreach (var (number, batch) in orders.Chunk(ServiceDesk.BatchSize).Index())
        {
            rejected += await context.StepAsync($"batch-{number}", async (step, stop) =>
            {
                var written = await context.AsApplication("import of orders").UpsertManyAsync("smp_order", ["smp_number"], batch, stop);
                using var request = new HttpRequestMessage(HttpMethod.Post, "imports") { Content = JsonContent.Create(new { batch = number, orders = batch.Length }) };
                request.Headers.Add("Idempotency-Key", step.IdempotencyKey);
                using var answer = await context.Service("erp").SendAsync(request, stop);
                answer.EnsureSuccessStatusCode();
                return written.Failures.Count;
            }, cancellationToken);
            var done = Math.Min(orders.Count, (number + 1) * ServiceDesk.BatchSize);
            await context.ReportAsync(new JobProgress(done * 100 / orders.Count, $"{done} of {orders.Count} orders"), cancellationToken);
        }

        return new ImportResult(lines.Length - rejected, rejected);

        object? Read(string line) => line.Split(';') is [{ Length: > 0 and <= 20 } number, var total] && decimal.TryParse(total, CultureInfo.InvariantCulture, out var amount)
            ? new { smp_number = number, smp_total = amount, smp_status = OrderStatus.Open, smp_accountid = input.AccountId } : null;
    }
}

/// <summary>A visitor knows the number and the postcode.</summary>
public sealed class NumberAndPostcode : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        var asked = (StatusQuestion)question.Input!;
        var query = FetchQuery.From("smp_case").Select("smp_caseid").Where("smp_number", Comparison.Equal, asked.CaseNumber).Where("smp_postcode", Comparison.Equal, asked.Postcode);
        var found = await question.AsApplication("find the case of a visitor").QueryAsync<Row>(query, new PageRequest(Size: 2), cancellationToken);
        return found.Items is [var only] ? AccessAnswer.AllowOnly(only.Id) : AccessAnswer.Deny("No single case fits.");
    }
}

/// <summary>In place of a real CAPTCHA: the word <c>person</c>.</summary>
public sealed class PersonCheck : IBotCheck
{
    public Task<bool> PassesAsync(string answer, AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(answer == "person");
}

/// <summary>Values of the choice in Dataverse.</summary>
public enum OrderStatus { Open = 192350000, Shipped = 192350001, Closed = 192350002 }

public sealed record CaseSearch([StringLength(50)] string Search = "", string? Page = null);

public sealed record CaseLine(
    [property: JsonPropertyName("smp_caseid")] Guid Id, [property: JsonPropertyName("smp_number")] string? Number,
    [property: JsonPropertyName("smp_title")] string? Title, [property: JsonPropertyName("statuscode@label")] string? Status);

public sealed record CaseId(Guid Id);

public sealed record CaseKey(Guid CaseId);

public sealed record CaseDetail(
    [property: JsonPropertyName("smp_caseid")] Guid Id, [property: JsonPropertyName("smp_number")] string? Number, [property: JsonPropertyName("smp_title")] string? Title,
    [property: JsonPropertyName("smp_description")] string? Description, [property: JsonPropertyName("statuscode@label")] string? Status, [property: JsonPropertyName("@version")] string Version);

public sealed record NewCase([StringLength(100, MinimumLength = 1)] string Title, [StringLength(4000)] string Description);

public sealed record Created(Guid Id);

public sealed record CaseChange(Guid CaseId, [StringLength(100, MinimumLength = 1)] string Title, [StringLength(4000)] string Description, string Version);

public sealed record CaseTag(Guid CaseId, Guid TagId);

public sealed record CaseChanged(Guid CaseId);

public sealed record NewComment(Guid CaseId, [StringLength(2000, MinimumLength = 1)] string Text);

public sealed record CommentRow(
    [property: JsonPropertyName("smp_text")] string? Text, [property: JsonPropertyName("smp_contactid")] Guid? ContactId, [property: JsonPropertyName("smp_contactid@label")] string? Author);

public sealed record Comment([property: JsonPropertyName("smp_text")] string? Text, string? Author, bool Mine);

public sealed record CommentList(IReadOnlyList<Comment> Items);

public sealed record CommentAdded(Guid? By);

/// <param name="CaseId">The case.</param>
/// <param name="IsTyping">Null only asks.</param>
public sealed record Presence(Guid CaseId, bool? IsTyping = null);

public sealed record Typing(Guid? Contact);

public sealed record TypingList(IReadOnlyList<Typing> Items);

public sealed record StatusQuestion([StringLength(20)] string CaseNumber, [StringLength(12)] string Postcode, string? Captcha = null);

public sealed record CaseStatus([property: JsonPropertyName("smp_title")] string? Title, [property: JsonPropertyName("statuscode@label")] string? Status);

public sealed record AccountLine([property: JsonPropertyName("accountid")] Guid Id, [property: JsonPropertyName("name")] string? Name);

public sealed record OrderKey(Guid OrderId);

public sealed record OrderNumber([property: JsonPropertyName("smp_number")] string Number);

public sealed record Price(decimal Amount);

public sealed record OrderImport(Guid AccountId, bool DryRun);

public sealed record Approval(bool Accepted, [StringLength(500)] string? Comment = null);

public sealed record ImportResult(int Imported, int Rejected);

public sealed record Closed(int Orders);

public sealed record OrderShipped([StringLength(20, MinimumLength = 1)] string Number, DateTimeOffset On);
