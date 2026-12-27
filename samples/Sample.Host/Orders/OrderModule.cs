using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Portaqor;

namespace Sample.Orders;

/// <summary>Accounts, the import of orders from a file, and the closing of shipped orders.</summary>
public sealed class OrderModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());

        // All accounts that the contact may read. An import needs more than that: it checks the permission to create on its own.
        p.Operation<AccountSearch, Page<AccountLine>>("account.list").OnList("account").Allow(Rule.Baseline()).Reads("name").ReadOnly()
            .Handle((context, input, cancellationToken) =>
            {
                var query = FetchQuery.From("account").Select("name").OrderBy("name");
                if (input.Search.Length > 0) query = query.Where("name", Comparison.Contains, input.Search);
                return context.List.QueryAsync<AccountLine>(query, new PageRequest(input.Page, 100), cancellationToken);
            });

        // The orders are created under the account of the input, so the originator must be allowed to create orders there.
        // Somebody else of the same account approves the import before it writes.
        var approver = Rule.All(Rule.Roles("Order Approver"), Rule.Custom<ImportingAccount>());
        p.Job<OrderImport, ImportResult>("orders.import").OnCreate("smp_order").Under("smp_accountid", "account", input => input.AccountId)
            .Allow(Rule.All(Rule.Roles("Order Desk"), Rule.Baseline())).Writes("smp_number", "smp_total", "smp_status")
            .AcceptsFile(OrderFile.MaxMb, OrderFile.Types)
            .Input<Approval>("approval", approver).Watch(Rule.Any(Rule.Owner(), approver)).StartableByPages()
            .Handle<ImportOrders>();

        CloseOrders.Register(p);
    }
}

/// <summary>Allows a contact of the account whose orders the import is for. The role alone says nothing about the account.</summary>
public sealed class ImportingAccount : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        if (question.Originator.ContactId is not { } id || question.Input is not OrderImport import) return AccessAnswer.Deny("Only a contact answers an import.");
        var contact = await question.AsApplication("find the account of an approver").ReadAsync("contact", id, ["parentcustomerid"], cancellationToken);
        return contact?.Get<Guid?>("parentcustomerid") == import.AccountId ? AccessAnswer.Allow() : AccessAnswer.Deny("The import is for another account.");
    }
}

public sealed record AccountSearch([StringLength(50)] string Search = "", string? Page = null);

public sealed record AccountLine([property: JsonPropertyName("accountid")] Guid Id, [property: JsonPropertyName("name")] string? Name);

public sealed record OrderImport(Guid AccountId, bool DryRun);

public sealed record Approval(bool Accepted, [StringLength(500)] string? Comment = null);

public sealed record ImportResult(int Imported, int Rejected, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RowsChecked = null);

public sealed record OrderNumber([property: JsonPropertyName("smp_number")] string Number);
