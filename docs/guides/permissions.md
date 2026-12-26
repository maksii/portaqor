# Permissions

Choose who may call an operation and which rows it reaches, and find out why a call was refused.

## How a call is decided

1. The portal token names the contact. It gives no right by itself.
2. The contact must be active.
3. The rule of the operation is asked once for each right that the call needs. The row must pass all of them.
4. The handler reaches only that row, or for a list the allowed rows, and only declared columns.

Every registration needs a rule, otherwise the service does not start. If the rule cannot be checked, the call is refused.

## Rules

| Kind | Rule | Allows |
| --- | --- | --- |
| Portal permissions | `Rule.Baseline()` | Rows that web roles and table permissions give |
| Access path | `Rule.Path(name)` | Rows reached from the contact through your tables |
| Your code | `Rule.Custom<T>()` | What your class answers |
| Your code with a permission check | `Rule.Advised<T>(rule)` | Your class sees the result and decides |
| Caller | `Rule.Roles(...)`, `Rule.SignedIn()`, `Rule.Systems()` | Contacts with a web role, any contact, systems and schedules |

Combine rules with `Rule.All` and `Rule.Any`. A caller rule alone opens **every row** of the table, so combine it with a row
rule. The `check` command lists open registrations.

Portal permissions, read on a case:

```csharp
p.Operation<ReadCase, CaseView>("case.read")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Reads("smp_title")
    .ReadOnly()
    .Handle((context, _, cancel) => context.Record.ReadAsync<CaseView>(cancel));

public sealed record ReadCase(Guid CaseId);
public sealed record CaseView(string Smp_Title);
```

Access path, the cases of a branch:

```csharp
p.Operation<ReadBranchCase, BranchCase>("case.branch")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read)
    .Allow(Rule.Path("branch"))
    .Reads("smp_title")
    .ReadOnly()
    .Handle((context, _, cancel) => context.Record.ReadAsync<BranchCase>(cancel));

public sealed record ReadBranchCase(Guid CaseId);
public sealed record BranchCase(string Smp_Title);
```

Your own code, here asking another system. It has 5 seconds to answer:

```csharp
p.Operation<ReadContract, ContractView>("contract.read")
    .OnRecord("smp_contract", input => input.ContractId, Privilege.Read)
    .Allow(Rule.Custom<ContractSystem>())
    .Reads("smp_number")
    .ReadOnly()
    .Handle((context, _, cancel) => context.Record.ReadAsync<ContractView>(cancel));

public sealed record ReadContract(Guid ContractId);
public sealed record ContractView(string Smp_Number);

public sealed class ContractSystem : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        if (question.Originator.ContactId is not { } contact || question.RecordId is not { } contract)
            return AccessAnswer.Deny("Only a contact can ask, and only for one contract.");
        using var answer = await question.Service("contracts").GetAsync($"access/{contract}/{contact}", cancellationToken);
        return answer.IsSuccessStatusCode ? AccessAnswer.Allow() : AccessAnswer.Deny("The contract system says no.");
    }
}
```

Caller and rows together, for managers only:

```csharp
p.Operation<CloseCase, CaseClosed>("case.close")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
    .Allow(Rule.All(Rule.Roles("Manager"), Rule.Baseline()))
    .Writes("smp_title")
    .Handle(async (context, _, cancel) =>
    {
        await context.Record.UpdateAsync(new { Smp_Title = "Closed" }, cancel);
        return new CaseClosed();
    });

public sealed record CloseCase(Guid CaseId);
public sealed record CaseClosed;
```

### When your application decides

For a Portaqor operation, choose `Rule.Custom<T>()` to make your own decision after token and active-contact checks.
For your own .NET endpoint, you can [verify a portal identity](../contracts.md#verify-a-portal-identity) and implement all
authorization there. A valid token alone grants no access.

Use `Rule.Advised<T>(rule)` when you want to see the permission check first. For example, a customer normally reads contracts
through portal permissions. A separate delegation service can also grant that customer access to one specific contract.

```csharp
p.Operation<ReadContract, ContractView>("contract.delegated")
    .OnRecord("smp_contract", input => input.ContractId, Privilege.Read)
    .Allow(Rule.Advised<DelegatedRead>(Rule.Baseline()))
    .Reads("smp_number")
    .ReadOnly()
    .Handle((context, _, cancel) => context.Record.ReadAsync<ContractView>(cancel));

public sealed record Delegation(bool MayRead);

public sealed class DelegatedRead : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancel)
    {
        if (question.Originator.ContactId is not { } contact || question.RecordId is not { } contract
            || question.Table != "smp_contract" || question.Privilege != Privilege.Read)
            return AccessAnswer.Deny("Only a single contract read is supported.");

        if (question.Advice is not { Outcome: AdviceOutcome.InsufficientRights, MissingPrivilege: Privilege.Read })
            return AccessAnswer.FollowRule();

        var grant = await question.Service("contracts").GetFromJsonAsync<Delegation>(
            $"delegations/{question.Site.Name}/{contact}/{contract}", cancel);
        return grant?.MayRead == true ? AccessAnswer.AllowOnly(contract) : AccessAnswer.Deny("No delegation.");
    }
}
```

Configure the named `contracts` service for your environment. It must check the site, contact and contract together.
The page receives the usual `denied` response if both checks refuse. A missing row and a row outside the filter look
the same. Portaqor still checks that the row exists and limits the handler to declared columns.

Use `FollowRule()` to keep the rule's row filter, including when it gives an empty list. Returning `AllowOnly` instead
makes your code responsible for those IDs. To require both grants, use `Rule.All` with the two rules.

See the [reference](../contracts.md#rules) for every rule and [optional rule checks](../contracts.md#optional-rule-checks).

## Access paths

A path is a chain of joins in the settings, from the contact to the row:

```json
{ "Portaqor": { "AccessPaths": { "branch": {
  "Target": "smp_case",
  "Steps": [
    { "To": "smp_access", "Via": "smp_granteecontactid", "Where": [ "statecode = 0" ] },
    { "To": "account", "Via": "smp_scopeaccountid", "IncludeDescendants": true },
    { "To": "smp_case", "Via": "smp_accountid" }
  ],
  "Allows": [ "read" ]
} } } }
```

See [access path settings](../contracts.md#access-paths).

## The permission model

Set `PermissionModel` for each site to what the portal uses. If it differs, `Rule.Baseline()` refuses.

- `Standard`: Portaqor applies the web roles and table permissions.
- `Enhanced` (a Microsoft preview): a row must also pass the record filters that Power Pages generates.

Web roles assigned to an account do not count, and two active roles with the same name count for nobody. `Custom` access works
only on an `Enhanced` site, and a query that joins other tables refuses the table.

On an `Enhanced` site, `ActAs` says who asks Dataverse:

| `ActAs` | Choose it when | Author in Dataverse | Protected columns |
| --- | --- | --- | --- |
| `Application` (default) | Almost always | The application user | Refused |
| `PortalUser` | Dataverse must apply filters and column security, or show the contact's user as author | The contact's user | Empty |

`PortalUser` needs the role `Portaqor Act For Contacts` on both application users. Its holder can act as any contact.

Power Pages lets every contact read their own contact and account there. `Rule.Baseline()` needs a table permission for them.

## Table permission rights

What `Rule.Baseline()` needs:

| Call | On the row | On the linked row | `Enhanced` also |
| --- | --- | --- | --- |
| Read | Read | | |
| Create | Create | | Read |
| Create under a parent | Create, Append To | Append | Read, Append and Append To on both |
| Change | Write, before and after | | Read |
| Set or change a lookup | Append To, plus Create or Write | Append, on the old row too | Append and Append To on both |
| Delete | Delete | | Read |
| Link or unlink many-to-many | Write, Append To | Append | Read, Append and Append To on both |

A create for which Portaqor fills the lookup to the contact or account counts as one under a parent on an `Enhanced` site.

For [files](files.md). A note permission and a row permission that both give Append and Append To are right on every site.

| File action | On the record | On the note | `Enhanced` also |
| --- | --- | --- | --- |
| List, download | Read | Read | |
| Upload | Read, Append | Create, Append To | Append and Append To on both |
| Replace | Read | Read, Write | |
| Delete | Read | Read, Delete | |

A note is a child row like any other: with `Standard`, one that your own operation creates or moves on `annotation` needs
what the table above says for it. With `Enhanced`, a new note needs Append and Append To on both rows, however it is made.
An [access path](#access-paths) that decides about the record of an upload has to allow `read` and `append`.

A `Parent` permission reaches child rows even if the parent permission has no Read. To hide child rows, change the child
permission.

Column permissions of the portal do not apply. List in `Reads` and `Writes` only what the contact may see and change. A
column that decides access, such as the owner or `parentcustomerid`, needs `ChangesAccess`.

A change of roles or permissions takes up to 60 seconds (`Decisions:MaxAge`).

## Public operations

Visitors who are not signed in reach only operations and jobs that say `.Public(...)`, with limits and a custom rule. Limits
slow guessing but do not stop it, so ask for details that are hard to guess. See
[public operations](../contracts.md#public-operations).

## Who made a change

Dataverse shows the application user or, with `PortalUser`, the contact's user. To store the contact, add lookups to `contact`
and let Portaqor fill them:

<!-- example: file CaseModule.cs -->
```csharp
using System.ComponentModel.DataAnnotations;
using Portaqor;

public sealed class CaseModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        p.StampOriginator("smp_case", onCreate: "smp_requestedbyid", onUpdate: "smp_lastchangedbyid");

        p.Operation<NewCase, CaseCreated>("case.create")
            .OnCreate("smp_case")
            .Allow(Rule.Baseline())
            .Writes("smp_title")
            .Handle(async (context, input, cancel) =>
                new CaseCreated(await context.NewRecords.CreateAsync(new { Smp_Title = input.Title }, cancel)));
    }
}

public sealed record NewCase([property: StringLength(100)] string Title);

public sealed record CaseCreated(Guid CaseId);
```

Deletes, links and actions are not stamped. Pages cannot set these columns, and they must not be used by a permission or an access path. On an `Enhanced` site a stamped new row needs Append and Append To
on its table. With `PortalUser`, a change needs Append there too, and give the web role Read and Append To on `contact` with
Self access.

## Why a call was denied

The page gets only `denied` and a reference, also for a row that does not exist.

- Production: open the reference on the [staff page](operations.md#the-staff-page).
- `Development`: send the same request to `/v1/{site}/explain/{operation}`. It runs no handler.

| The reason says | Do this |
| --- | --- |
| `No table permission of the contact gives …` | Add the right to a permission of one of the contact's web roles |
| `No row with this ID fits the rules.` | Check the row's lookup against the access type |
| `The caller has none of the web roles …` | Assign the role to the contact |
| `The contact is not active …` | Activate the contact |
| `The baseline is refused: …` | Correct `PermissionModel` |
| `The contact has no mapped user …` | Sign in to the portal once |
| `… decides about access …` | Declare `ChangesAccess` |
| `… does not declare DeletesChildRows` | Declare it on the operation |
| `… protected by column security …` | Remove the column, or use `PortalUser` |

On an `Enhanced` site a missing right can mean that Power Pages has not generated it. Look for failed system jobs named
`PredicateAuth`, then save the table permission again.
