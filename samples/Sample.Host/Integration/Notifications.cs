using System.ComponentModel.DataAnnotations;
using Portaqor;
using Sample.Cases;

namespace Sample.Integration;

/// <summary>Anonymous notices for readers of one case, visitors to one page and everyone connected to this portal.</summary>
public sealed class Notifications : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        // The orders page has no record. Its key is fixed here, never a URL or a job ID from the browser.
        p.Scope("page").WithoutRecord("Any signed-in contact can visit the orders page.").Allow(Rule.SignedIn());
        p.Message<PageOpened>("page.opened", "case", "page");
        p.Message<Visit>("visit.started", "case", "page");
        p.Operation<Visit, None>("orders.opened").WithoutRecord("VisitId identifies a visit to Orders and selects no record.").Allow(Rule.SignedIn())
            .Handle((context, input, cancel) => OpenedAsync(context, "page", "orders", input.VisitId, cancel));

        // The case scope in CaseModule also checks each reader. No contact ID travels in the message.
        p.Operation<CaseVisit, None>("case.opened").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline())
            .Handle((context, input, cancel) => OpenedAsync(context, "case", input.CaseId, input.VisitId, cancel));

        // A reset can lose the marker. A separate operation can never announce another visit, even on an older host.
        p.Operation<Visit, None>("orders.opened.marker").WithoutRecord("Restore the marker for this visit to Orders.").Allow(Rule.SignedIn())
            .Handle((context, input, cancel) => MarkAsync(context, "page", "orders", input.VisitId, cancel));
        p.Operation<CaseVisit, None>("case.opened.marker").OnRecord("smp_case", input => input.CaseId, Privilege.Read).Allow(Rule.Baseline())
            .Handle((context, input, cancel) => MarkAsync(context, "case", input.CaseId, input.VisitId, cancel));

        // The case board shows a review request in one active tab of each authorized reader.
        p.Message<ReviewRequestedOnBoard>("board.review", LiveDelivery.OneActiveTab, "case-form");
        p.Operation<CaseKey, None>("case.request-review").OnRecord("smp_case", input => input.CaseId, Privilege.Read)
            .Allow(Rule.All(Rule.Baseline(), Rule.Roles("Notice Publisher")))
            .Handle(async (context, input, cancel) =>
            {
                await context.Live.SendAsync("case-form", input.CaseId, new ReviewRequestedOnBoard(), cancel);
                return None.Value;
            });

        // A broadcast reaches even visitor streams. Keep it suitable for the public and let only a publisher send it.
        p.Broadcast<Maintenance>("maintenance");
        p.Operation<ScheduleNotice, None>("maintenance.announce").WithoutRecord("A maintenance window for the site.").Allow(Rule.Roles("Notice Publisher"))
            .Handle(async (context, input, cancel) =>
            {
                await context.Live.BroadcastAsync(new Maintenance(DateTimeOffset.UtcNow.AddMinutes(input.Minutes)), cancel);
                return None.Value;
            });
    }

    private static async Task<None> OpenedAsync(OperationContext context, string scope, ScopeKey key, Guid visitId, CancellationToken cancel)
    {
        // Use one scope as well as one transaction. An independent permission check could delay a contact-wide marker.
        await MarkAsync(context, scope, key, visitId, cancel);
        await context.Live.SendToOthersAsync(scope, key, new PageOpened(), cancel);
        return None.Value;
    }

    private static async Task<None> MarkAsync(OperationContext context, string scope, ScopeKey key, Guid visitId, CancellationToken cancel)
    {
        await context.Live.SendToSelfAsync(scope, key, new Visit(visitId), cancel);
        return None.Value;
    }
}

public sealed record Visit(Guid VisitId);
public sealed record CaseVisit(Guid CaseId, Guid VisitId);
public sealed record PageOpened;
public sealed record ReviewRequestedOnBoard;
public sealed record ScheduleNotice([Range(1, 1440)] int Minutes);
public sealed record Maintenance(DateTimeOffset StartsAt);
