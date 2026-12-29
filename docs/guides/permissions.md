# Permissions

Start with `Rule.Baseline()` when a signed-in contact should have the same row access as their Power Pages web
roles and table permissions allow. Declare the columns separately. Portaqor doesn't apply portal column permissions.

## How a call is decided

1. Portaqor verifies the [Power Pages ID token](implicit-grant.md) and checks that the contact is active.
2. The operation's rule must allow each required privilege. For example, changing a lookup also checks the linked rows.
3. `context.Record`, `context.List` and `context.NewRecords` enforce the rule and declared columns.
   A [separate application write](#write-a-row-the-contact-cannot-access-in-power-pages) requires explicit server code.

A missing rule prevents startup. An unsupported check denies access. To diagnose a refusal, use the
[reference from the error response](#why-a-call-was-denied).

## Rules

| Kind | Rule | Allows |
| --- | --- | --- |
| Portal permissions | `Rule.Baseline()` | Rows that web roles and table permissions give |
| Access path | `Rule.Path(name)` | Rows reached from the contact through your tables |
| Your code | `Rule.Custom<T>()` | Rows or callers your evaluator allows |
| Your code with a permission check | `Rule.Advised<T>(rule)` | Your evaluator can keep the original filter, deny access or grant specific rows |
| State of a row | `Rule.Where("statuscode = 1")`, `Rule.WhereRow<T>(...)` | Rows that fit a [condition](../contracts.md#conditions-on-rows), beside a rule about the caller |
| A later row | `Rule.MayCreate(...)` | Contacts who [may create this row](../contracts.md#ask-whether-a-row-may-be-created) on the portal |
| Contact | `Rule.Roles(...)`, `Rule.SignedIn()` | Contacts with a web role, active signed-in contacts |
| Incoming system | `Rule.Callers("orderflow")` | Only the named [incoming callers](integrations.md#order-changes), matched exactly |
| Automation | `Rule.Systems()` | Registered systems and schedules |

**A caller rule alone opens every row of the table.** Use `Rule.All` to require both a role and a row check.
Use `Rule.Any` when either grant is sufficient. Run `check` to find open registrations.

For a job started by an incoming event, combine `Rule.Callers("orderflow")` with `Rule.Custom<T>()` using
`Rule.All` if your application must authorize the mapped job input. Check the authenticated caller in
`question.Originator` and the target in `question.RecordId`. A contact ID in an event does not sign in that contact.

When a list rule grants no rows, an operation can return an empty page. A job needs a grant to start.
An authorized query can still return no matching records.

### Read a case with portal permissions

This operation requires Read on the selected case and exposes only `smp_title`.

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

### Read a case through a branch

Use the [`branch` path](#access-paths) when your own tables describe which accounts a contact manages.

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

### Ask another system

This evaluator gives a contract service five seconds to answer. Configure `contracts` as a named service
and ensure it checks the supplied contact against the requested contract.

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

### Require both a role and write access

Only managers who can write this case may close it.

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

### Read only for people who may write

Some reads are meant for editors, such as the choices of an edit form. Register the operation with Read and
add `RequiresAlso`. It stays read-only and needs no idempotency key.

```csharp
p.Operation<EditForm, EditChoices>("case.edit-form")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read)
    .Allow(Rule.Baseline())
    .RequiresAlso(Privilege.Write)
    .Reads("smp_title")
    .ReadOnly()
    .Handle((context, _, cancel) => context.Record.ReadAsync<EditChoices>(cancel));

public sealed record EditForm(Guid CaseId);
public sealed record EditChoices(string Smp_Title);
```

A contact who may only read the case gets `denied`. The handler still cannot change the row, because the extra
right only decides who may call. Run [`check`](../contracts.md#commands-and-health) to list every extra right.

- On `OnList` the query returns only rows with all the rights.
- Live scopes, jobs and [files](../contracts.md#files) take `RequiresAlso` as well. On a job it applies to starting, watching,
  cancelling and sending input, wherever the rule asks for rights on the row.
- The rule must ask for rights: `Rule.Baseline()`, `Rule.Path` or `Rule.Custom`. Startup fails for a rule such as `Rule.Roles` alone,
  which would let everybody pass who may read. `MayCreate` alone checks only the right to create a different row.
  With `Rule.Any(Rule.Baseline(), Rule.Roles("Manager"))` a manager needs no further right.
- On an [`Enhanced`](#the-permission-model) site, lists and live scopes judge the extra right by the table permissions and record filters.
  The Dataverse roles of the contact's user still decide when something is written.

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

### Write a row the contact cannot access in Power Pages

Choose which row the operation authorizes.

- **The contact may read a case, but only staff can see its parent.** Check the case with `Rule.Baseline()`.
  Take the parent ID from a lookup that only trusted staff can set. Use
  [`context.AsApplication(reason)` for the parent update](../contracts.md#update-a-related-row-as-the-application).
  This uses the application user's rights. The handler must enforce the relationship and choose the table,
  column and value itself. Never accept a second target ID from the page for this update.
- **Your application decides who may act on the case itself.** Use `Rule.Custom<T>()` and `context.Record`.
  Portaqor verifies the token and checks the active contact. Your evaluator can grant one specific write
  without a Power Pages table permission. The operation's target and declared columns still apply.

For example, a reviewer may flag a case for staff without reading its contents. The page supplies only a case ID.
This example uses the [additional Yes/No column](../contracts.md#update-a-related-row-as-the-application)
`smp_urgent` on `smp_case`. Register and [configure the service](../contracts.md#outgoing-calls) named
`reviews` to check the assignment for that site, contact and case.

```csharp
p.Operation<FlagCase, None>("case.flag")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
    .Allow(Rule.Custom<AssignedReviewer>())
    .Writes("smp_urgent")
    .RequireAudit()
    .Handle(async (context, _, cancel) =>
    {
        await context.Record.UpdateAsync(new { smp_urgent = true }, cancel);
        return None.Value;
    });

public sealed record FlagCase(Guid CaseId);
public sealed record ReviewPermission(bool MayFlag);

public sealed class AssignedReviewer : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancel)
    {
        if (question.Originator.ContactId is not { } contact || question.RecordId is not { } id
            || question.Table != "smp_case" || question.Privilege != Privilege.Write)
            return AccessAnswer.Deny("Only a single case write is supported.");

        var grant = await question.Service("reviews").GetFromJsonAsync<ReviewPermission>(
            $"assignments/{question.Site.Name}/{contact}/{id}", cancel);
        return grant?.MayFlag == true ? AccessAnswer.AllowOnly(id) : AccessAnswer.Deny("No assignment.");
    }
}
```

Portaqor checks the grant again before writing. If the assignment has ended, the write fails. The application
user needs the Dataverse rights to carry out the operation. Keep the evaluator read-only because it can run
more than once.

## Access paths

The `branch` path follows the contact's active `smp_access` rows to accounts, includes their descendants and
allows Read on the matching cases. It grants no writes. The [tutorial](tutorial.md#4-an-access-path) adds role and
expiry checks.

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

Set `PermissionModel` to match the site's authorization model. The site's data model is a separate setting
that Portaqor detects automatically. If authorization models differ, `Rule.Baseline()` denies access. The service still
starts, because other rules work. The log, the staff page and `check` then show a warning that begins with `The baseline is refused`.

- `Standard` applies Power Pages [web roles and table permissions](https://learn.microsoft.com/en-us/power-pages/security/table-permissions).
- [`Enhanced` (Microsoft preview)](https://learn.microsoft.com/en-us/power-pages/security/unify-pages-security-with-dataverse)
  also requires each row to pass the record filters Power Pages generates.

Assign roles to contacts. Roles assigned to accounts don't count. `Rule.Roles` matches names exactly.
If two active roles on the site have the same name after ignoring case and surrounding spaces, neither name
can authorize a call or receive a role notification. `WebRoles` and `Authorization.Roles` omit those names.
Table permissions still use role IDs.
Power Pages `Custom` table permissions require `Enhanced`. If a Custom permission query joins other tables, Portaqor
refuses the baseline for that table. This restriction is separate from `Rule.Custom<T>()` in your code.

On an `Enhanced` site, choose which identity queries Dataverse with `ActAs`.

| `ActAs` | Choose it when | Author in Dataverse | Protected columns |
| --- | --- | --- | --- |
| `Application` (default) | Almost always | The application user | Refused |
| `PortalUser` | Dataverse must apply filters and column security, or show the contact's user as author | The contact's user | Empty |

`PortalUser` needs the role `Portaqor Act For Contacts` on both application users. Its holder can act as any contact.

On these sites, Power Pages lets contacts read their own contact and account. For `Rule.Baseline()`, add an
explicit table permission for each.

## Web roles on child permissions

When a table permission has `Parent` access, `Rule.Baseline()` follows the chain to the first permission
whose access type differs from `Parent`. This is the root. The contact must have at least one of the
root's web roles. By default, children inherit those roles, as described in
[Configure child permissions](https://learn.microsoft.com/en-us/power-pages/security/table-permissions#configure-child-permissions).
A role linked only to a child grants nothing through that chain. A root without roles grants nothing.

Each permission in the chain must be active. The row must match the root's scope and every relationship
along the chain. The child permission specifies the rights on the child table. A parent can grant access
to its children even without Read on its own table. To hide child rows, change the child permission.
On an `Enhanced` site the generated record filters and rights still apply.

For example, a membership permission with Contact access lists Member and Reviewer. Its child permission
allows Read and Write on orders. An older export still lists only Member on that child.
Assume the order belongs to the contact's membership and no other permission grants access.

| Web role | Default | Strict |
| --- | --- | --- |
| Member | Read and Write | Read and Write |
| Reviewer only | Read and Write | Denied |
| Neither | Denied | Denied |

For the strict behavior of 1.1.1, set `RequireChildPermissionRoles` to `true` on that site.
In addition to a root role, the contact needs a matching role at **each** child that lists roles.
Different roles can satisfy different levels. A child with an empty list adds no requirement.
The setting affects Portaqor only. It applies wherever the site uses the baseline, including operations,
jobs, files and live scopes.

Run [`check`](../contracts.md#commands-and-health) and review **Notices** on the staff page.
For a valid, active chain, a warning names the site and tables when the child and root
both list roles and their lists differ. Compare the permissions in Power Pages and manage inherited roles
on the root. Review the [upgrade steps](upgrade.md#review-child-permissions) before changing an existing site's policy.

### Check a hierarchy of custom tables

Suppose a contact belongs to one organization through a membership row. An order points to the
membership, an order line points to the order, and a delivery points to the line.

1. Give the Member web role Contact access through the membership's contact lookup. On each child
   permission, choose Parent access and the relationship to the preceding table. Grant Read at each
   level you intend to show. Grant Write only on the tables the contact can edit.
2. Create one branch for that contact and one for another contact. Compare the IDs from the portal
   and the operation at each level. A list should contain only the first branch. Check individual
   reads and updates separately, including a row from the second branch.
3. If the portal Web API reports a nested lookup error, compare the same rows with a Liquid FetchXML
   query on a page signed in as that contact. An error response alone tells you nothing about which
   rows the contact can read.
4. With enhanced authorization, check that Power Pages has generated a record filter for each
   restricted table and privilege. A matching parent role alone cannot grant a child row when the
   corresponding privilege is missing. Repeat the checks after the portal applies permission changes.

In the [1.1.2 checks](https://github.com/maksii/portaqor/pull/6), the standard site returned the
expected branch through eight levels in Portaqor. The native Web API reported a nesting error at
level four. Liquid also failed on the full chain, so we compared the deepest results with the
rows created for the test. On the enhanced site, Power Pages granted Read through level three.
Both the portal and Portaqor denied the next table. This describes the grants in that test.
Check the privileges on your site before drawing conclusions about depth.

## Table permission rights

For `Rule.Baseline()`, grant the rights in the row and linked row columns. On enhanced sites, add the rights in the last column.

| Call | On the row | On the linked row | `Enhanced` also |
| --- | --- | --- | --- |
| Read | Read | | |
| Create | Create | | Read |
| Create under a parent | Create, Append To | Append | Read, Append and Append To on both |
| Change | Write, before and after | | Read |
| Set or change a lookup | Append To, plus Create or Write | Append, on the old row too | Append and Append To on both |
| Delete | Delete | | Read |
| Link or unlink many-to-many | Write, Append To | Append | Read, Append and Append To on both |

On an `Enhanced` site, use the **Create under a parent** row when Portaqor fills a contact or account lookup.

For [files](files.md), check the record and its note separately. Granting Append and Append To on both covers
the link requirements for uploads on either model.

| File action | On the record | On the note | `Enhanced` also |
| --- | --- | --- | --- |
| List, download | Read | Read | |
| Upload | Read, Append | Create, Append To | Append and Append To on both |
| Replace | Read | Read, Write | |
| Delete | Read | Read, Delete | |

For `Standard`, operations that create or move `annotation` rows directly follow the first table.
For `Enhanced`, every new note requires Append and Append To on both rows.
An [access path](#access-paths) that decides about the record of an upload has to allow `read` and `append`.

Column permissions of the portal do not apply. List in `Reads` and `Writes` only what the contact may see and change. A
column that decides access, such as the owner or `parentcustomerid`, needs `ChangesAccess`.

## How long permissions last

By default, an operation can use roles and permissions up to 60 seconds old (`Decisions:MaxAge`).
Portaqor reuses the active role IDs and names for that contact on that site. Refreshing either the
site permissions or the contact's assignments resolves the roles again.
Set `.MaxDecisionAge(TimeSpan.Zero)` on a registration to ask Dataverse every time.

**After a schema change**, the service can keep table metadata for up to an hour. If you add a
relationship to an existing table and immediately use it in a child permission, a running instance
may still deny those rows. Publish the lookup, then restart the instances one at a time or allow
the metadata to refresh. Verify the new path with a signed-in contact before routing traffic to it.
Changing the decision age alone does not refresh the table schema.

To keep the role and permission caches while asking for the record every time, set
`Decisions:MaxRecordAge` to `00:00:00`. For one sensitive operation, job, file registration or scope, use
`.MaxRecordAge(TimeSpan.Zero)` on that registration. A positive duration lets callers reuse a
successful check up to that age. The shortest of the host record limit, registration record limit
and effective decision age applies. When a handler checks a scope or starts or checks another job,
the shorter limits of the two registrations apply.

A read-only operation that needs only the record ID and version can share a successful record check
with another operation or a [live scope](live-updates.md#choose-how-often-to-check-a-scope). On each instance,
concurrent tabs wait for one query when the site, contact, Dataverse identity, row, privileges, rule and filter match.
Starting and running a job use separate grants for the page and worker. Shared queries have their own trace,
so a page trace alone can undercount Dataverse requests. Each check runs your custom evaluator again.
Portaqor never caches a refusal. A read of declared data,
a version comparison or a write still reads the row. A simple baseline read on a site using
`PortalUser` can share a check made as the same mapped user. An application query for a mixed rule
or a join cannot use that grant.

For an operation that changes shared state, such as a typing indicator, you can require Write on
the case and still share its check. Use `SharesRecordCheck()` only if a recently revoked grant may
remain usable for the chosen age.

```csharp
p.ServerState<Typing>("typing", TimeSpan.FromSeconds(15), durable: false);
p.Operation<TypingCase, None>("case.typing")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read | Privilege.Write)
    .Allow(Rule.Baseline()).SharesRecordCheck()
    .MaxDecisionAge(TimeSpan.FromMinutes(1))
    .Handle(async (context, _, cancel) =>
    {
        var viewer = context.Originator.ContactId!.Value.ToString("D");
        await context.State.SetAsync("typing", context.Record.Id, viewer, new Typing(true), cancel);
        return None.Value;
    });

public sealed record TypingCase(Guid CaseId);
public sealed record Typing(bool Active);
```

The operation still needs a request key. It may change shared state, send messages to viewers or start
a separately authorized job. The record exposes only `Id` and `Table`. The host rejects registrations
without an ID selector or with declared columns, links, access changes or `ExpectsVersion`.
Dataverse writes, message execution and token access fail in the handler, including through
`AsApplication`. Application reads and queries still run as the application without a permission
check. For a fresh, permission-filtered read of the record, omit `SharesRecordCheck()` and declare
the columns with `Reads`.

A Read grant never grants Write. On a `PortalUser` site the first check also asks Dataverse for the
mapped user's rights. Only a positive answer can be reused. When the table requires stored filters
instead, or an additional join must run as the application, the check runs again on every call.
Zero age keeps the Dataverse restrictions and disables reuse.

The age starts before the query. A hit does not extend it. A write through Portaqor or a verified Dataverse
row event clears the affected record checks. Use `context.Access.ClearContactAsync` or
`context.Access.ClearSiteAsync` to clear permissions for a contact or site. Other instances receive a
PostgreSQL notification and clear their caches on reconnect. A notification can be delayed or lost,
so choose an age you can tolerate even without it. Open streams apply changes at the next check.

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

Portaqor skips stamping for deletes, links and actions. Pages can't set the stamp columns.
Keep those columns out of permissions and access paths.

On `Enhanced` sites, creating a stamped row requires Append and Append To on its table. With `PortalUser`,
updates also need Append on that table. Give the web role Read and Append To on `contact` with Self access.

## Why a call was denied

A missing row and a row outside the rule both return `denied` and a reference.

- In production, look up the reference on the [staff page](operations.md#the-staff-page).
- In `Development`, send the same request to `/v1/{site}/explain/{operation}`. It skips the handler.

| The reason says | Do this |
| --- | --- |
| `No table permission of the contact gives …` | Check the table privileges of the contact's web roles |
| `No row with this ID fits the rules.` | Check the row's lookup against the access type and [web roles on child permissions](#web-roles-on-child-permissions) |
| `The caller has none of the web roles …` | Check the role assignment on the contact |
| `The contact is not active …` | Confirm whether the contact should still have access before reactivating it |
| `The baseline is refused: …` | Correct `PermissionModel` |
| `The contact has no mapped user …` | Sign in to the portal once |
| `… decides about access …` | Declare `ChangesAccess` |
| `… does not declare DeletesChildRows` | Declare it on the operation |
| `… protected by column security …` | Remove the column, or use `PortalUser` |

On an `Enhanced` site a missing right can mean that Power Pages has not generated it. Look for failed system jobs named
`PredicateAuth`, then save the table permission again.
