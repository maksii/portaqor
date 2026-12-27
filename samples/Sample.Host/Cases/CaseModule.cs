using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Portaqor;

namespace Sample.Cases;

/// <summary>The cases of a contact and of its account: list, read, create, change, tag, delete, and the files on a case.</summary>
public sealed class CaseModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        // Every write of a case records who asked for it, which Dataverse does not know: the application user writes.
        p.StampOriginator("smp_case", onCreate: "smp_requestedbyid", onUpdate: "smp_lastchangedbyid");
        p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
        // A row in the search results is not an open form. Only the editor follows this second scope.
        p.Scope("case-form").OnRecord("smp_case").Allow(Rule.Baseline()).TrackPresence();
        p.Message<CaseEdited>("case.edited", "case-form");
        p.Operation<CaseKey, ViewerCount>("case.viewers").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
            .Allow(Rule.Baseline()).ReadOnly()
            .Handle(async (context, input, cancel) => new ViewerCount(await context.Live.Presence.CountAsync("case-form", input.CaseId, cancel)));
        p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All)
            .Accepts(3, ".txt", ".pdf", ".png").AnnounceChanges("case");
        p.Webhook<CaseChanged>("case.changed");

        p.Operation<CaseSearch, Page<CaseLine>>("case.list").OnList("smp_case").Allow(Rule.Baseline()).Reads("smp_number", "smp_title", "statuscode").ReadOnly()
            .Handle((context, input, cancellationToken) =>
            {
                var query = FetchQuery.From("smp_case").Select("smp_number", "smp_title", "statuscode").OrderBy("smp_number");
                if (input.Search.Length > 0) query = query.Where("smp_title", Comparison.Contains, input.Search);
                return context.List.QueryAsync<CaseLine>(query, new PageRequest(input.Page, 25), cancellationToken);
            });

        p.Operation<CaseId, CaseDetail>("case.read").OnRecord("smp_case", input => input.Id, Privilege.Read).Allow(Rule.Baseline())
            .Reads("smp_number", "smp_title", "smp_description", "statuscode").ReadOnly()
            .Handle((context, _, cancellationToken) => context.Record.ReadAsync<CaseDetail>(cancellationToken));

        // The new case belongs to the contact. Somebody with a role may also create it for the account, so the handler says which one is meant.
        p.Operation<NewCase, Created>("case.create").OnCreate("smp_case").Allow(Rule.Baseline()).Writes("smp_number", "smp_title", "smp_description")
            .Lookup("smp_contactid", "contact").ChangesAccess("smp_contactid")
            .Handle(async (context, input, cancellationToken) => new Created(await context.NewRecords.CreateAsync(
                new { smp_number = $"W-{context.Reference}", smp_title = input.Title, smp_description = input.Description, smp_contactid = context.Originator.ContactId },
                cancellationToken)));

        // A separate operation for an account case. The account must pass the parent check.
        p.Operation<NewAccountCase, Created>("case.create-for-account").OnCreate("smp_case").Under("smp_accountid", "account", input => input.AccountId)
            .Allow(Rule.Baseline()).Writes("smp_number", "smp_title", "smp_description")
            .Handle(async (context, input, cancellationToken) => new Created(await context.NewRecords.CreateAsync(
                new { smp_number = $"W-{context.Reference}", smp_title = input.Title, smp_description = input.Description }, cancellationToken)));

        // The version that the page read protects the change of somebody else: an old one gives "conflict".
        p.Operation<CaseChange, None>("case.update").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline())
            .Writes("smp_title", "smp_description").ExpectsVersion(input => input.Version)
            .Handle(UpdateAsync);

        // The collaborative editor also tells everyone on this form how many contacts have it open.
        p.Operation<CaseChange, None>("case.form.save").OnRecord("smp_case", input => input.CaseId, Privilege.Read | Privilege.Write)
            .Allow(Rule.Baseline()).Writes("smp_title", "smp_description").ExpectsVersion(input => input.Version)
            .Handle(async (context, input, cancel) =>
            {
                var count = await context.Live.Presence.CountAsync("case-form", input.CaseId, cancel);
                await UpdateAsync(context, input, cancel);
                await context.Live.SendAsync("case-form", input.CaseId, new CaseEdited(Guid.CreateVersion7(), count), cancel);
                return None.Value;
            });

        // A partial edit. Only the description is writable. An explicit null clears it.
        p.Operation<DescriptionChange, CaseDescriptionView>("case.describe").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline())
            .Reads("smp_description").Writes("smp_description").ExpectsVersion(input => input.Version)
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.Record.UpdateAsync(new { smp_description = input.Description }, cancellationToken);
                await context.Live.ChangedAsync("case", input.CaseId, cancellationToken);
                await context.Webhooks.SendAsync(new CaseChanged(input.CaseId), cancellationToken);
                return await context.Record.ReadAsync<CaseDescriptionView>(cancellationToken);
            });

        p.Operation<CaseTag, None>("case.tag").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline())
            .Links("smp_case_smp_tag", "smp_tag").ExpectsVersion(input => input.Version)
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.Record.LinkAsync("smp_case_smp_tag", input.TagId, cancellationToken);
                return None.Value;
            });

        p.Operation<CaseTag, None>("case.untag").OnRecord("smp_case", input => input.CaseId, Privilege.Write).Allow(Rule.Baseline())
            .Links("smp_case_smp_tag", "smp_tag").ExpectsVersion(input => input.Version)
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.Record.UnlinkAsync("smp_case_smp_tag", input.TagId, cancellationToken);
                return None.Value;
            });

        // A job with many short steps, to show how a page follows one for long: each step waits, then reports.
        p.Job<Checklist, ChecklistDone>("case.checklist").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline())
            .StartableByPages().Resubmittable().Handle(async (context, input, cancellationToken) =>
            {
                for (var number = 1; number <= input.Checks; number++)
                {
                    await context.StepAsync($"check-{number}", async (_, stop) =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(input.Seconds), stop);
                        await context.ReportAsync(new JobProgress(number * 100 / input.Checks, $"{number} of {input.Checks} checks"), stop);
                    }, cancellationToken);
                }

                return new ChecklistDone(input.Checks);
            });

        p.Operation<CaseDeletion, None>("case.delete").OnRecord("smp_case", input => input.CaseId, Privilege.Delete).Allow(Rule.Baseline())
            .ExpectsVersion(input => input.Version).DeletesChildRows()
            .Handle(async (context, input, cancellationToken) =>
            {
                await context.Record.DeleteAsync(cancellationToken);
                await context.Live.ChangedAsync("case", input.CaseId, cancellationToken);
                return None.Value;
            });
    }

    private static async Task<None> UpdateAsync(RecordContext context, CaseChange input, CancellationToken cancel)
    {
        await context.Record.UpdateAsync(new { smp_title = input.Title, smp_description = input.Description }, cancel);
        await context.Live.ChangedAsync("case", input.CaseId, cancel);
        await context.Webhooks.SendAsync(new CaseChanged(input.CaseId), cancel);
        return None.Value;
    }
}

public sealed record ViewerCount(int Count);

public sealed record CaseEdited(Guid EventId, int Count);

public sealed record CaseSearch([StringLength(50)] string Search = "", string? Page = null);

public sealed record CaseLine(
    [property: JsonPropertyName("smp_caseid")] Guid Id, [property: JsonPropertyName("smp_number")] string? Number,
    [property: JsonPropertyName("smp_title")] string? Title, [property: JsonPropertyName("statuscode@label")] string? Status);

public sealed record CaseId(Guid Id);

public sealed record CaseKey(Guid CaseId);

public sealed record CaseDetail(
    [property: JsonPropertyName("smp_caseid")] Guid Id, [property: JsonPropertyName("smp_number")] string? Number, [property: JsonPropertyName("smp_title")] string? Title,
    [property: JsonPropertyName("smp_description")] string? Description, [property: JsonPropertyName("statuscode@label")] string? Status,
    [property: JsonPropertyName("@version")] string Version);

public sealed record NewCase([StringLength(100, MinimumLength = 1)] string Title, [StringLength(4000)] string Description);

public sealed record NewAccountCase(Guid AccountId, [StringLength(100, MinimumLength = 1)] string Title, [StringLength(4000)] string Description);

public sealed record Created(Guid Id);

public sealed record CaseChange(Guid CaseId, [StringLength(100, MinimumLength = 1)] string Title, [StringLength(4000)] string Description, [Required] string Version);

public sealed record DescriptionChange(Guid CaseId, [StringLength(4000)] string? Description, [Required] string Version);

public sealed record CaseDescriptionView(
    [property: JsonPropertyName("smp_description")] string? Description,
    [property: JsonPropertyName("@version")] string Version);

public sealed record CaseTag(Guid CaseId, Guid TagId, [Required] string Version);

public sealed record CaseDeletion(Guid CaseId, [Required] string Version);

public sealed record CaseChanged(Guid CaseId);

public sealed record Checklist(Guid CaseId, [Range(1, 200)] int Checks, [Range(0, 60)] int Seconds);

public sealed record ChecklistDone(int Checks);
