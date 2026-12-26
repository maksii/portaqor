# API and extension contract

What you register in .NET, what a page calls over HTTP, and every setting. Pages use the
[browser client](../src/client/README.md).

The examples use invented tables with the prefix `smp_`. Lines that start with `p.` belong in the `Register` method of a
module, with the types beside it.

## Host

A complete `Program.cs`:

```csharp
using Azure.Core;
using Azure.Identity;
using Portaqor;

var builder = WebApplication.CreateBuilder(args);
var ids = builder.Configuration.GetSection("Identities");
var pages = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(ids["Pages"]));
var jobs = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(ids["Jobs"]));

builder.AddPortaqor(p =>
{
    p.DataverseToken(async (request, cancel) =>
    {
        var identity = request.Purpose is DataversePurpose.Jobs ? jobs : pages;
        var scope = new Uri(request.Url, ".default").AbsoluteUri;
        var token = await identity.GetTokenAsync(new TokenRequestContext([scope]), cancel);
        return new DataverseToken(token.Token, token.ExpiresOn);
    });
    p.Add<CaseModule>();
});

var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);
```

| Call | Meaning |
| --- | --- |
| `AddPortaqor` | Once. All registrations are made in it, directly or in modules |
| `DataverseToken` | Required, once. Asked for a token for each environment and purpose. The token is kept until shortly before it ends |
| `Add<TModule>()` | Runs `Register` of an `IPortaqorModule` with a constructor without parameters |
| `Services` | The services of the host, for your own classes |
| `AddAdmin()` | Adds the staff page at `/admin`, from the package `Portaqor.Admin`. Needs the settings [`Admin`](#staff-page) |
| `MapPortaqor` | Adds all addresses of the [HTTP API](#http-api) and the health checks |
| `RunPortaqorAsync` | Runs a [command](#commands-and-health), or serves until shutdown |

`Purpose` is `Pages` or `Jobs`. With two application users, a large job does not use up the limits of the pages.

A module groups what belongs together:

```csharp
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Portaqor;

public sealed class CaseModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        p.Operation<UpdateCase, CaseView>("case.update")
            .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
            .Allow(Rule.Baseline())
            .Reads("smp_title")
            .Writes("smp_title")
            .Lookup("smp_accountid", "account", input => input.AccountId)
            .ChangesAccess("smp_accountid")
            .ExpectsVersion(input => input.Version)
            .Handle(async (context, input, cancel) =>
            {
                await context.Record.UpdateAsync(new { Smp_Title = input.Title, Smp_AccountId = input.AccountId }, cancel);
                await context.Live.ChangedAsync("case", input.CaseId, cancel);
                var row = await context.Record.ReadAsync<CaseRow>(cancel);
                return new CaseView(row.Title, row.Version);
            });

        p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
    }
}

public sealed record UpdateCase(
    Guid CaseId, [StringLength(200, MinimumLength = 1)] string Title, [Required] string Version, Guid? AccountId);

public sealed record CaseView(string Title, string Version);

public sealed record CaseRow(
    [property: JsonPropertyName("smp_title")] string Title,
    [property: JsonPropertyName("@version")] string Version);
```

What you do not register does not exist. The start checks all registrations and settings and lists every mistake. Names of
operations, jobs, sites and all other registrations have 1 to 63 lower-case letters, digits, `.` or `-`, and start with a
letter or digit.

### Verify a portal identity

If your own ASP.NET Core endpoint decides access itself, inject `IPortalIdentityVerifier` from `AddPortaqor`. Choose the
site in server code. For example, add this after `app.MapPortaqor();` to let only the contact in your application's
`PreviewContact` setting try a new feature.

<!-- example: endpoints -->
```csharp
app.MapGet("/preview", async (HttpContext http, IPortalIdentityVerifier verifier) =>
{
    http.Response.Headers.CacheControl = "no-store";
    var identity = await verifier.VerifyAsync("customers", http.Request);
    if (identity is null) return Results.Unauthorized();
    if (!Guid.TryParse(app.Configuration["PreviewContact"], out var allowed) || identity.ContactId != allowed)
        return Results.StatusCode(403);
    return Results.NoContent();
});
```

Send the same page [headers](#http-api), including `Portaqor-Client` and a single bearer token. The verifier checks the
origin, headers and token against that site's pinned keys. An unknown site, a query string, a preflight, a job key or a
failed check gives `null`. Success gives `Site` (name, environment and website ID), `ContactId` and `ExpiresAt` from the token.
The verifier leaves the body and `HttpContext.User` alone.

Verification itself makes no Dataverse or database call. The host still needs its usual settings and startup checks.
[Secure your endpoint](guides/security.md#your-own-endpoints) separately. Use [custom rules](#custom-rules) for registered
operations that need your policy and the usual checks.

## Operations

A page calls an operation and gets its result in the answer. The first step after `p.Operation<TInput, TResult>(name)`
says what it is about:

| First step | Handler gets | Checked |
| --- | --- | --- |
| `OnRecord(table, input => id, privilege)` | `context.Record` | The row that the page names |
| `OnRecord(table, privilege)` | `context.Record` | The row that a [custom rule](#custom-rules) finds, for example by number and postcode |
| `OnList(table)` | `context.List` | Every query gets the permission filter |
| `OnCreate(table)` | `context.NewRecords` | Every new row |
| `WithoutRecord(reason)` | None of these | Only the rule about the caller. The reason is for reviewers |

The other methods come in any order. `Handle` ends the registration.

| Method | Meaning |
| --- | --- |
| `Allow(rule)` | Required. The [rule](#rules) |
| `Reads(columns)` | Columns that the handler can read, filter and sort by. The caller then also needs Read |
| `ReadsFrom(table, columns)` | Columns of a joined table. Rows of that table are **not** checked: every caller of the operation sees these columns |
| `Writes(columns)` | Columns that the handler can write |
| `Lookup(column, table, id, rule)` | A lookup that the handler can write. The linked row is checked too. With `id` only this row or null can be written |
| `Links(relationship, table, id, rule)` | The same for a many-to-many relationship, used with `LinkAsync` and `UnlinkAsync` |
| `ChangesAccess(columns)` | Needed when a written column or relationship decides about access |
| `DeletesChildRows()` | Needed when deleting the row also deletes other rows |
| `ExpectsVersion(input => version)` | The call is a `conflict` when the row has changed since the page read this version. Null or empty skips the check. Use an input field marked `[Required]` to require a version |
| `ReadOnly()` | The handler changes nothing. The call needs no idempotency key, and for contacts it works without PostgreSQL |
| `AcceptsFile(maxMb, extensions)` | The call needs one file, found in `context.File` |
| `OnSites(sites)` | Only on these sites. Default: all |
| `Limits(bodyKb, perMinute)` | Default: 1024 KB without a file, and 60 calls a minute for each contact on each instance |
| `TimeLimit(time)` | Default: 30 seconds, and 10 minutes for upload, replace and download of [files](#files) and for starting a job with a file. At most one day |
| `MaxDecisionAge(time)` | How old cached roles and permissions can be. Default: 60 seconds. Zero always asks. At most one hour |
| `RequireAudit()` | The audit entry is stored before the work, and if that fails nothing runs. Without this it is stored with the result |
| `Logs(input => fields)` | Fields of the input for detailed logs. Without it, none |
| `Public(limits, reference)`, `BotCheck<T>(answer)` | See [public operations](#public-operations) |

`Lookup` and `Links` need Append To on the changed row, and Append on the row that it links to and on the one it linked
to before. Their rule is the one of the operation, unless you name another.

A handler is a lambda, or a class with its own services in the constructor: `Handle<THandler>()` with
`IHandler<TContext, TInput, TResult>`. Handlers, rules and bot checks come from dependency injection and need no
registration.

### Input and result

Both are JSON with camelCase names. Enums are texts.

- Constructor parameters without a default value are required. Unknown, repeated and wrong fields are refused, and so is
  null where the type does not allow it.
- Data annotations and `IValidatableObject` are checked, also in nested types. An empty GUID and the character U+0000
  are refused.
- `object`, `JsonElement`, `JsonNode` and extension data stop the start: declare every field.
- `None` as input or result is `{}`. `OutgoingFile` as result sends a file, always as a download.

A handler refuses a call with an exception. Only the message of `InvalidField` reaches the page:

```csharp
p.Operation<ShipOrder, None>("order.ship")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Reads("smp_status")
    .Writes("smp_shippedon")
    .Handle(async (context, input, cancel) =>
    {
        if (input.On > DateTimeOffset.UtcNow)
            throw PortaqorException.InvalidField("on", "This time is in the future.");
        var order = await context.Record.ReadAsync<OrderState>(cancel);
        if (order.Smp_Status == OrderStatus.Closed)
            throw new PortaqorException(ErrorCode.Conflict, "The order is closed.");
        try
        {
            await context.Record.UpdateAsync(new { Smp_ShippedOn = input.On }, cancel);
        }
        catch (PortaqorException refusal) when (refusal.Code is ErrorCode.Invalid)
        {
            throw PortaqorException.InvalidField("on", "This order cannot be shipped on that day.");
        }

        return None.Value;
    });

public sealed record ShipOrder(Guid OrderId, DateTimeOffset On);
public sealed record OrderState(OrderStatus Smp_Status);
public enum OrderStatus { Open = 1, Shipped = 2, Closed = 3 }
```

| What happens | The page gets |
| --- | --- |
| Any other exception of the handler | `failed` and a reference number |
| A plug-in or synchronous workflow refuses a change: the status 500 with a plug-in error number, or `ErrorCode.Invalid` in the handler | `invalid` and a reference number. A job fails at once |
| Dataverse answers 403 or 404 | `denied` |
| A plug-in crashes with a status below 500 | `failed` |
| Dataverse answers above 500, or 500 with another number | `failed` or `unavailable` |

A plug-in message can contain personal data. Read it in `PortaqorException.PlugInMessage` or turn on
[detailed logging](guides/operations.md) to see the redacted message in the host logs. Portaqor keeps the message
out of page responses and the staff journal.

### Context

Every handler of an operation, job or event has these members:

| Member | Content |
| --- | --- |
| `Originator` | Who caused the work: a contact with its ID, a visitor, a system or a schedule with its name |
| `Site`, `Sites` | The portal. For work of a system or schedule, all its portals |
| `Authorization` | The rule and the web roles that allowed it |
| `Reference` | The number that the page, the log and the audit show, such as `7KQ2-M4XD` |
| `Information` | Fields that the page has sent. **Not trusted** |
| `Logger` | Adds site, originator, operation, job and reference to each line |
| `Jobs`, `Live`, `State`, `Webhooks` | See [jobs](#jobs), [live updates](#live-updates) and [webhooks](#outgoing-webhooks) |
| `Access` | `ClearContactAsync` and `ClearSiteAsync` forget cached permissions on every instance |
| `Service(name)` | An `HttpClient` for a registered [service](#outgoing-calls) |
| `AsApplication(reason)` | Dataverse with all rights of the application user and **without a permission check**. Each use is logged |
| `AddAuditNote(text)` | Adds a line to the audit. Use no names or other personal data |

What an operation starts or sends with `Jobs`, `Live`, `State` and `Webhooks` is stored with its result, and not at all
when it fails. `State.TrySetAsync` acts at once.

`Information` holds only declared fields, checked for length and pattern. GUIDs in a value become `{id}` unless you set
`mayContainIds: true`. `StampOriginator` fills columns on every write of the table, over what the handler passes: a lookup
gets the contact, a text column a value such as `contact:{id}` or `system:erp`. When a table permission uses the
`onUpdate` column, checked updates of the table are denied.

```csharp
p.AdditionalInformation("page", maxLength: 200, pattern: "/[a-z0-9/-]*");
p.StampOriginator("smp_case", onCreate: "smp_requestedbyid", onUpdate: "smp_lastchangedbyid");
```

For unit tests, derive from the context classes and `AccessQuestion`: their members are virtual.

## Rules

Everything that you register needs a rule. A rule about rows decides which rows are allowed. A rule about the caller
says yes or no.

| Rule | About | Allows |
| --- | --- | --- |
| `Rule.Baseline()` | Rows | What the web roles and table permissions of the portal allow |
| `Rule.Path(name)` | Rows | Rows that a configured [access path](#access-paths) reaches from the contact |
| `Rule.Custom<T>(decidesBy)` | Rows or caller | What your own code allows |
| `Rule.Advised<T>(rule, decidesBy)` | Rows or caller | Your decision after an [optional rule check](#optional-rule-checks) |
| `Rule.Roles(names)` | Caller | A contact with one of these web roles on this site |
| `Rule.SignedIn()` | Caller | Every signed-in, active contact |
| `Rule.Systems()` | Caller | Registered systems and schedules |
| `Rule.Owner()` | Caller | Only for watching, cancelling and answering a job: who has started it and still passes its start rule |
| `Rule.All(rules)` | Both | What every part allows |
| `Rule.Any(rules)` | Both | What at least one part allows |

- There is no "not". A check that fails denies.
- **A rule about the caller alone opens every row of the table.** Combine it:
  `Rule.All(Rule.Roles("Manager"), Rule.Baseline())`. `check` lists such registrations.
- On an `Enhanced` site the contact's Dataverse user must be allowed too
  ([how](guides/permissions.md#the-permission-model)).

### Custom rules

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

| The question is about | How to see it | Answers that count |
| --- | --- | --- |
| No row | `Table` is null. For a scope, `ScopeKey` is set | `Allow`, `Deny` |
| A known row | `RecordId` is set | `Allow`, `AllowOnly` with this ID, `Deny` |
| A new row | `Privilege` contains `Create`. `Parent` is the row named by `Under` | `Allow`, `Deny` |
| A list | Nothing of the above | `AllowOnly` with at most 500 IDs, `AllowAll`, `Deny` |
| A row to find | Nothing of the above, and the first step was `OnRecord` without an ID | `AllowOnly` with one ID, `Deny` |

- Any other answer, an exception or no answer within 5 seconds denies. Answers are not cached.
- `Input` is the validated input, `Changes` the new values. Name in `decidesBy` every column that the rule looks at.
- A rule can be asked again, for a running job or a followed row.
- When Dataverse or a service is not reachable, the page gets `unavailable`.

### Optional rule checks

`Rule.Advised<T>(Rule.Baseline())` gives an `IAccessEvaluator` the result of a portal permission check. You can also
check one `Rule.Path(name)` or `Rule.Roles(names)`. Combine the resulting rule with others using `All` or `Any`.
Only an active contact reaches this evaluator. Jobs and live subscriptions check the contact again when they reauthorize.

`AccessQuestion` gives you the contact in `Originator.ContactId`, the site, the requested privileges and the target.
`WebRoles` lists role names for context. Use `Rule.Roles` to check a name because duplicate names are ambiguous.
`Advice` is null in ordinary custom rules. In an advised rule, `Advice.Rule` identifies the check and `Advice.Outcome`
reports its result.

| Outcome | Meaning |
| --- | --- |
| `Allowed` | The checked rule allows the request. A role check alone says nothing about individual rows. |
| `InsufficientRights` | The rule refuses the caller or finds no matching row. `MissingPrivilege` names the first requested right that failed or `None` for a role check. `Reason` is for server code only. |
| `Conditional` | A filter applies to a list, a row to find or values to write. The check gives no guarantee that any row passes. |

Return `AccessAnswer.FollowRule()` to enforce the original rule with its filters, or `Deny(reason)` to refuse.
Other valid [custom answers](#custom-rules) give **independent access**, including when the check found insufficient
rights. For a list, `AllowAll()` grants every row. Use `Rule.All` for a mandatory restriction. Role-only checks can
open every row when followed.

The evaluator decides only its own rule. On an `Enhanced` site a baseline check still protects secured columns
and requires portal checks on linked rows. A write that fails its extra Read check reports `Write` as the requested
privilege. A missing mapped user or a missing or unreadable generated grant blocks the baseline check.

Unsupported checks and ambiguous role names fail closed. A service outage cannot become an override.
A named row can require an extra ID lookup for each right. Writes check the proposed values again. See the
[delegated read example](guides/permissions.md#when-your-application-decides).

## Rows and values

A handler reaches only rows that passed the rule and only declared columns. Anything else throws, and the page gets
`failed`.

| Class | Members |
| --- | --- |
| `context.Record` | `Id`, `Table`, `Version`, `ReadAsync<T>`, `UpdateAsync`, `DeleteAsync`, `LinkAsync`, `UnlinkAsync` |
| `context.List` | `QueryAsync<T>` for a page of rows, `QueryAllAsync<T>` for all, page after page |
| `context.NewRecords` | `CreateAsync`, `CreateManyAsync` |
| `context.AsApplication(reason)` | The same for every table, and `UpsertAsync`, `UpdateManyAsync`, `UpsertManyAsync`, `ExecuteAsync` for actions, `Url` and `GetTokenAsync` for Microsoft's SDK |

**Reading.** Each property of the type is a column, named by `[JsonPropertyName]` or in lower case. Use one type for
the row and another for the page.

| Name | Content |
| --- | --- |
| `smp_title` | The value. A lookup is a `Guid` or `RowReference`, a choice an `int` or enum |
| `smp_status@label` | The text of a choice, or the name of a linked row. A linked name needs `ReadsFrom` with the name column of that table |
| `customer.name` | A column of a joined table, by the alias in the query |
| `@version` | The version of the row, for `ExpectsVersion` |

Properties that are no columns need `[JsonIgnore]`. `Row` takes whatever was read: `row.Get<string>("smp_title")`.

**Writing.** Give an object or a dictionary with the columns to change. A null clears a column. Values: text, yes/no,
numbers, `Guid`, `RowReference`, `DateTimeOffset`, `DateOnly`, enums, and `int[]` for several choices. A date-and-time
column takes a `DateTimeOffset`, a *Date only* column a `DateOnly`.

An update is checked before and after the change. A change by somebody else in between ends the call as `conflict`.

The contact's sign-in columns are not read or written, also not by `AsApplication`. Its `ExecuteAsync` and `GetTokenAsync`
are limited only by the application user's security roles. Tables with web roles, permissions, invitations and site
settings cannot be registered or joined. `systemuser` and `team` can only be joined, for the name.

### Editing and deleting a case

The [sample module](../samples/Sample.Host/Cases/CaseModule.cs) registers each operation separately.
[Try it locally](guides/try.md#edit-an-account-case) with two signed-in contacts.

| Operation | What the page sends |
| --- | --- |
| `case.create` | `title`, `description`. The handler takes the contact from the request identity |
| `case.create-for-account` | `title`, `description`, `accountId`. `Under` checks the account and fills its lookup |
| `case.list` | Optional `search` and `page`. Use the previous answer's `nextToken` as `page` |
| `case.read` | `id` from the create result or `smp_caseid` from the list |
| `case.update` | `caseId`, `version`, `title`, `description` |
| `case.describe` | `caseId`, `version`, `description`. Send null to clear it. The title stays the same |
| `case.tag`, `case.untag` | `caseId`, `version`, `tagId`. The handler names the relationship |
| `case.delete` | `caseId`, `version`. The handler declares `DeletesChildRows()` because Dataverse also deletes related rows such as comments |

Use `@version` from `case.read` as `version`. On `conflict`, read the case again and let the person review the new
values before saving or deleting. Updates and deletions also send the version with the write. For a tag or untag,
Portaqor checks the case version before calling the handler. The link request itself carries no case version, so it
cannot detect a concurrent case edit after that check or a change to the link alone.
Missing and inaccessible cases both return `denied`.

### Lists

```csharp
p.Operation<CaseFilter, Page<CaseItem>>("case.list")
    .OnList("smp_case")
    .Allow(Rule.Any(Rule.Baseline(), Rule.Path("branch")))
    .Reads("smp_title", "createdon", "smp_accountid")
    .ReadsFrom("account", "name")
    .ReadOnly()
    .Handle(async (context, input, cancel) =>
    {
        var query = FetchQuery.Parse($"""
            <fetch>
              <entity name="smp_case">
                <attribute name="smp_title" />
                <order attribute="createdon" descending="true" />
                <filter>
                  <condition attribute="smp_title" operator="begins-with" value="{input.Title}" />
                </filter>
                <link-entity name="account" from="accountid" to="smp_accountid" link-type="outer" alias="customer">
                  <attribute name="name" />
                </link-entity>
              </entity>
            </fetch>
            """);
        var page = await context.List.QueryAsync<CaseListRow>(query, new PageRequest(input.Next, 25), cancel);
        var items = page.Items.Select(row => new CaseItem(row.Id, row.Title, row.Customer));
        return new Page<CaseItem>([.. items], page.NextToken);
    });

public sealed record CaseFilter([StringLength(50)] string Title = "", string? Next = null);
public sealed record CaseItem(Guid Id, string Title, string? Customer);
public sealed record CaseListRow(
    [property: JsonPropertyName("smp_caseid")] Guid Id,
    [property: JsonPropertyName("smp_title")] string Title,
    [property: JsonPropertyName("customer.name")] string? Customer);
```

The result is your filter **and** the permission filter. A contact whose permissions reach no row gets an empty page.

- A page has 50 rows by default and at most 500. `NextToken` lasts 24 hours and works for the same caller and query.
- `FetchQuery.Parse` takes only an interpolated text, and a value can only be the value of a condition. There is also a
  builder: `FetchQuery.From("smp_case").Select("smp_title").Where("smp_priority", Comparison.In, 2, 3).OrderBy("createdon")`.
- Possible: `attribute`, `order`, `filter`, `condition`, `value`, and `link-entity` with `inner`, `outer`, `any` or
  `not any`.
- Not possible: aggregates, `distinct`, `top`, own paging, all columns, and operators about the current user or a
  hierarchy.

### New rows

```csharp
p.Operation<NewComment, Created>("case.comment")
    .OnCreate("smp_comment")
    .Under("smp_caseid", "smp_case", input => input.CaseId)
    .Allow(Rule.Baseline())
    .Writes("smp_text")
    .Handle(async (context, input, cancel) =>
        new Created(await context.NewRecords.CreateAsync(new { Smp_Text = input.Text }, cancel)));

public sealed record NewComment(Guid CaseId, [StringLength(2000, MinimumLength = 1)] string Text);
public sealed record Created(Guid Id);
```

`Under` names the parent. Portaqor checks it and writes the lookup. Without a parent, it fills the lookup to the contact
or account when a permission needs it.

A note is a row like any other: created with `OnCreate("annotation")` on a site with standard authorization, it needs
`Create` and `Append To` on the note and `Append` on its record. With enhanced authorization it needs `Append` and
`Append To` on both.

`CreateManyAsync` returns a `BulkResult`: `Ids` with null for each failed row, and `Failures` with index and reason. One
failed row does not stop the others.

## Files

`p.Files` offers the notes of a row as files. Portaqor passes them through and keeps no copy.

```csharp
p.Files("case.files", "smp_case")
    .Allow(Rule.Baseline())
    .Notes(Rule.Baseline())
    .Can(FileActions.All)
    .Accepts(10, ".pdf", ".png", ".txt");
```

| Operation | Input | Result |
| --- | --- | --- |
| `case.files.list` | `recordId`, `page` | `items` with `id`, `name`, `contentType`, `size`, `createdOn`, `mine`, and `nextToken` |
| `case.files.upload` | `recordId`, and the file | The new item |
| `case.files.download` | `recordId`, `fileId` | The file |
| `case.files.replace` | `recordId`, `fileId`, and the file | The new item |
| `case.files.delete` | `recordId`, `fileId` | `{}` |

- `Allow` is the rule for the row, `Notes` the one for its notes. A note rule other than `Rule.Baseline()` is asked about
  the row: Read for list and download, Write for the rest.
- An upload asks `Allow` for `Read` and `Append` on the row: an access path there has to allow `read` and `append`.
- `Can` takes `List`, `Download`, `Upload`, `Replace`, `Delete` or `All`.
- Lists have 50 files a page, newest first. [Which notes are files](architecture.md#files).
- Only the uploader can replace or delete a file.
- A file operation [tells no page](guides/files.md) about the change.
- The extension must be accepted and, for common types, the first bytes must fit. Dataverse's limits also apply.
- An `IFileScanner` in the host's services scans every upload. A refused file is `wrong_type`.
- [Job](#jobs) files wait in PostgreSQL, or in your `ITemporaryFileStore`.

## Public operations

An operation or job is open to visitors who are not signed in only when it says so:

```csharp
p.Operation<StatusQuestion, StatusAnswer>("case.status")
    .OnRecord("smp_case", Privilege.Read)
    .Allow(Rule.Custom<NumberAndPostcode>())
    .Public(
        new PublicLimits(BodyKb: 4, Seconds: 10, PerAddressPerMinute: 10, PerReferencePerHour: 20),
        reference: input => input.CaseNumber)
    .BotCheck<Captcha>(input => input.Captcha)
    .Reads("smp_title", "statuscode")
    .ReadOnly()
    .Handle(async (context, _, cancel) =>
    {
        var row = await context.Record.ReadAsync<StatusRow>(cancel);
        return new StatusAnswer(row.Title, row.Status);
    });

public sealed record StatusQuestion(
    [StringLength(20)] string CaseNumber, [StringLength(12)] string Postcode, string? Captcha = null);

public sealed record StatusAnswer(string Title, string Status);

public sealed record StatusRow(
    [property: JsonPropertyName("smp_title")] string Title,
    [property: JsonPropertyName("statuscode@label")] string Status);

public sealed class NumberAndPostcode : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        var asked = (StatusQuestion)question.Input!;
        var query = FetchQuery.From("smp_case").Select("smp_caseid")
            .Where("smp_number", Comparison.Equal, asked.CaseNumber)
            .Where("smp_postcode", Comparison.Equal, asked.Postcode);
        var found = await question.AsApplication("find the case of a visitor")
            .QueryAsync<Row>(query, new PageRequest(Size: 2), cancellationToken);
        return found.Items is [var only] ? AccessAnswer.AllowOnly(only.Id) : AccessAnswer.Deny("No single case fits.");
    }
}

public sealed class Captcha : IBotCheck
{
    public async Task<bool> PassesAsync(string answer, AccessQuestion question, CancellationToken cancellationToken)
    {
        using var result = await question.Service("captcha").PostAsJsonAsync("verify", new { answer }, cancellationToken);
        return result.IsSuccessStatusCode;
    }
}
```

| Topic | Public operations and jobs |
| --- | --- |
| Rule | Needs a `Custom` part. Beside it only `Systems` |
| Limits | All four are required and count over all instances. They replace `Limits` and `TimeLimit` |
| `reference` | The input field that names the row. Calls are limited for each value and address |
| Bot check | Runs before the rule. No answer in 5 seconds counts as failed |
| Refusals | All are `denied`, after the same minimum time |
| Proxy | `Portaqor:Proxy` must be set, or the service does not start |
| Without PostgreSQL | `unavailable` |
| Signed-in contacts | Same rule and bot check, with the limits for contacts |

## Jobs

A job is work that continues without the page. It is stored in PostgreSQL and runs at least once.

```csharp
p.Job<None, ImportResult>("case.import")
    .OnCreate("smp_import")
    .Allow(Rule.All(Rule.Baseline(), Rule.Roles("Case manager")))
    .Writes("smp_name", "smp_externalid")
    .AcceptsFile(10, ".csv")
    .StartableByPages()
    .Handle<ImportRows>();

public sealed record ImportResult(int Created);

public sealed class ImportRows : IHandler<CreateJobContext, None, ImportResult>
{
    private const int Size = 100;

    public async Task<ImportResult> HandleAsync(CreateJobContext context, None input, CancellationToken cancellationToken)
    {
        await using var file = await context.File.OpenReadAsync(cancellationToken);
        using var reader = new StreamReader(file);
        var names = (await reader.ReadToEndAsync(cancellationToken)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var failures = new List<ItemFailure>();
        for (var first = 0; first < names.Length; first += Size)
        {
            var start = first;
            var failed = await context.StepAsync($"rows-{start}", async (step, cancel) =>
            {
                var rows = names.Skip(start).Take(Size)
                    .Select((name, i) => (object)new { Smp_Name = name, Smp_ExternalId = $"{step.IdempotencyKey}/{i}" })
                    .ToList();
                var result = await context.NewRecords.CreateManyAsync(rows, cancel);
                // "conflict": an attempt that was interrupted has created this row already.
                return result.Failures.Where(failure => failure.Reason != "conflict")
                    .Select(failure => failure with { Index = start + failure.Index }).ToList();
            }, cancellationToken);
            failures.AddRange(failed);
            var done = Math.Min(names.Length, start + Size);
            var progress = new JobProgress(done * 100 / names.Length, $"{done} of {names.Length} rows");
            await context.ReportAsync(progress, cancellationToken);
        }

        context.PartlySucceeded(failures);
        return new ImportResult(names.Length - failures.Count);
    }
}
```

A job takes the first steps and most methods of [operations](#operations). `ReadOnly` and `ExpectsVersion` are only for
operations, and a job cannot return a file. These methods are only for jobs:

| Method | Meaning |
| --- | --- |
| `StartableByPages()` | Pages can start it. Without this, only handlers and schedules can |
| `Resubmittable()` | Staff can [start a fresh job](guides/jobs.md#retry-or-submit-again) for the original contact. Cannot be combined with `Public` or `AcceptsFile` |
| `Watch(rule)`, `Cancel(rule)` | Who can see and who can cancel it. Default: `Rule.Owner()` |
| `Input<T>(name, rule)` | An input that the job can wait for. Default rule: `Rule.Owner()` |
| `Attempts(count)` | Attempts before it fails. Default: 5 |
| `TimeLimit(time)` | For each attempt. Default: one hour |
| `AtMost(count)` | How many can run at once for one site, over all instances |
| `FromVersion(version, convert)` | Converts stored input of an older version. See [versions](#versions-of-a-job) |
| `SharedWith(sites)` | The same contact can follow, cancel and answer it on these sites too |

Handlers use `context.Jobs`: `StartAsync(name, input)`, `StartAsync(name, input, file)`,
`SendInputAsync(id, input, value)` and `CancelAsync(id)`. The rules of the job are checked for the originator of the
handler.

### Steps, progress and results

- **A handler can run several times**, after an error, a restart or a wait. `StepAsync` returns the saved result of a
  finished step, so put every effect into a step.
- A step name is unique within the job. Its result has at most 64 KB as JSON.
- An interrupted step runs again. Give `step.IdempotencyKey` to the other system, or store it in a key column.
- `ReportAsync` stores progress at most once a second: percent, a text, and up to 4 KB of data.
- `PartlySucceeded(failures)` ends the job as `partly_succeeded`.
- `context.File` is the job's file, deleted when the job ends.
- Access is checked before every attempt and every 30 seconds. A public job's rule runs only at the start.

### Waiting for input

```csharp
p.Job<CloseCase, None>("case.close", version: 2)
    .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Writes("smp_closereason")
    .Input<Approval>("approval", Rule.All(Rule.Roles("Case manager"), Rule.Baseline()))
    .Watch(Rule.Any(Rule.Owner(), Rule.Roles("Case manager")))
    .FromVersion(1, old =>
    {
        old["reason"] ??= "Not given";
        return old;
    })
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
    {
        var approval = await context.WaitForAsync<Approval>("approval", TimeSpan.FromDays(3), cancel);
        if (!approval.Value.Accepted) throw new PermanentJobException("The manager has not agreed.");
        await context.StepAsync("close", (_, stop) =>
            context.Record.UpdateAsync(new { Smp_CloseReason = input.Reason }, stop), cancel);
        return None.Value;
    });

public sealed record CloseCase(Guid CaseId, [StringLength(200)] string Reason);
public sealed record Approval(bool Accepted);
```

`WaitForAsync` ends the attempt and frees the worker. When the input arrives, the handler starts from the top and this
line returns it, with `From` for the sender. Call it outside steps. After the deadline the job fails.

### How an attempt ends

| The handler | The job |
| --- | --- |
| Returns | `succeeded` or `partly_succeeded` |
| Throws `PermanentJobException` | `failed` at once. The page sees the message |
| Throws `PortaqorException` with `Invalid` or `Denied` | `failed` or `denied` at once |
| Meets an outage (`Unavailable`), or the service shuts down | Queued again. This does not count as an attempt. After an outage it waits as long as the other side asks, or else 5 seconds that double up to 45 seconds |
| Throws anything else, or reaches the time limit | Runs again after 10 seconds, 30 seconds, 2 minutes and 10 minutes, then `failed` |

### Versions of a job

Raise `version` when stored input no longer fits the type, and give a `FromVersion` for each older version. Give a step
a new name when its result changes.

### Job states

| State | Next |
| --- | --- |
| `queued` | `running`, `cancelled` |
| `running` | `waiting`, `queued` for another attempt, or a final state |
| `waiting` for input | `queued` when the input arrives, `failed` after the deadline, or `cancelled` |
| `succeeded`, `partly_succeeded`, `failed`, `cancelled`, `denied` | Final. Staff can retry a `failed` job unless they have already submitted a replacement |

A cancelled job gets no further attempt, but a running handler that goes on can still finish it. The state as JSON, without empty members:

```json
{
  "id": "0197a3c2-5b1e-7c44-9d3a-2f6b8e0c1a57",
  "type": "case.import",
  "state": "partly_succeeded",
  "version": 9,
  "percent": 100,
  "step": "250 of 250 rows",
  "result": { "created": 249 },
  "failures": [ { "index": 17, "reason": "invalid" } ],
  "reference": "7KQ2-M4XD"
}
```

| Member | Content |
| --- | --- |
| `version` | Grows with every change |
| `percent`, `step`, `data` | The last progress |
| `result`, `failures` | After success |
| `waitingFor`, `deadline` | Name of the input, and until when, in state `waiting` |
| `code` | Why a finished job has no success: an [error code](#errors), `time_limit`, `worker_lost`, `input_deadline` or `discarded_after_restore` |
| `message` | The text of `PermanentJobException` |

### Schedules

```csharp
p.Job<Cleanup, None>("draft.cleanup")
    .WithoutRecord("Works on the drafts of everybody.")
    .Allow(Rule.Systems())
    .Handle(async (context, input, cancel) =>
    {
        var dataverse = context.AsApplication("delete old drafts");
        var old = FetchQuery.Parse($"""
            <fetch>
              <entity name="smp_draft">
                <attribute name="smp_draftid" />
                <filter><condition attribute="modifiedon" operator="olderthan-x-days" value="{input.Days}" /></filter>
              </entity>
            </fetch>
            """);
        await foreach (var row in dataverse.QueryAllAsync<Row>(old, cancel))
            await dataverse.DeleteAsync("smp_draft", row.Id, cancel);
        return None.Value;
    });

p.Schedule("nightly-cleanup", "0 3 * * *", "Europe/Berlin")
    .Starts("draft.cleanup", new Cleanup(90))
    .MissedRuns(Missed.RunOnce);

public sealed record Cleanup([Range(1, 3650)] int Days);
```

- Use five cron fields and an IANA time zone. The first run is after registration. At most one instance queues each occurrence.
- The job's start rule must accept `Rule.Systems()`. A schedule cannot supply a file.
- With `Missed.Skip` (default), the scheduler queues the newest occurrence up to five minutes late. Set a positive
  `StartWithin(TimeSpan)` to change this window. A busy queue can delay execution further.
- `MissedRuns(Missed.RunOnce)` queues the newest occurrence however late it is. Omit `StartWithin` in this case.
- Unfinished runs prevent another run, including a manual start or a staff retry of a previous failure.
- With several environments, use `OnSites` with sites of one environment. The job runs once for the group and belongs to its first site.
- `context.Schedule` gives the [original due time and skipped count](guides/jobs.md#schedule-a-job) on every attempt.

## Live updates

Pages follow scopes, such as one row, and hear about changes.

```csharp
p.Scope("order").OnRecord("smp_order").Allow(Rule.Baseline());
p.Message<Notice>("notice", "order");
p.State<Editing>("editing", "order", expiresAfter: TimeSpan.FromSeconds(45));

p.Operation<EditOrder, EditAnswer>("order.edit")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Handle(async (context, input, cancel) =>
    {
        var me = new Editing(context.Originator.ContactId);
        var isMine = await context.State.TrySetAsync("editing", input.OrderId, input.Field, me, cancel);
        if (isMine)
            await context.Live.SendAsync("order", input.OrderId, new Notice($"{input.Field} is being edited."), cancel);
        return new EditAnswer(isMine, await context.State.GetAsync<Editing>("editing", input.OrderId, cancel));
    });

public sealed record EditOrder(Guid OrderId, [RegularExpression("[a-z]{1,30}")] string Field);
public sealed record EditAnswer(bool IsMine, IReadOnlyDictionary<string, Editing> Fields);
public sealed record Notice(string Text);
public sealed record Editing(Guid? Contact);
```

| Registration | Meaning |
| --- | --- |
| `Scope(name).OnRecord(table)` | One row for each key. The rule is asked with Read, for each receiver |
| `Scope(name).WithoutRecord(reason)` | Your own keys: 1 to 64 letters, digits, `_` or `-`. A custom rule finds the key in `ScopeKey` |
| `OnSites`, `SharedWith` | Where the scope exists, and other sites of the environment that also get its events |
| `Message<T>(name, scopes)` | A message for these scopes. Without a scope it can go only to one contact. Each type once |
| `Broadcast<T>(name)` | A separate public message type for all authorized streams of a site, including visitor job streams |
| `State<T>(name, scope, expiresAfter)` | Shared values that end by themselves after 1 second to 1 day |

| In a handler | Effect |
| --- | --- |
| `Live.ChangedAsync(scope, key)` | Tells pages to read the row again. Usual after every save |
| `Live.SendAsync(scope, key, message)` | Sends a message to the pages that follow the scope |
| `Live.SendToOthersAsync(scope, key, message)` | As `SendAsync`, excluding every tab of the sending contact. Requires a contact |
| `Live.SendToSelfAsync(scope, key, message)` | As `SendAsync`, limited to the sending contact's tabs that follow this key. Requires a contact |
| `Live.BroadcastAsync(message)` | Sends a registered broadcast to all current streams of the sites of this call. Visitors cannot send |
| `Live.SendToContactAsync(contactId, message)` | Sends a message to all open pages of one contact |
| `State.GetAsync`, `SetAsync`, `RemoveAsync` | Reads, sets or removes an entry. Pages get `state` and read it with an operation |
| `State.TrySetAsync` | Sets an entry unless somebody else holds it. It informs people and does not protect data |

A handler that runs for a contact reaches only keys that the scope's rule allows them. A message or value has at most
64 KB, and messages can arrive twice.

### Page opens and site notices

To notify the other viewers of an order, follow the `order` scope with its row ID. Register a message with
`p.Message<PageOpened>("page.opened", "order")`. Once per page open, call a write operation that requires Read on
the same order. In its handler use `await context.Live.SendToOthersAsync("order", input.OrderId, new PageOpened(), cancel)`.
An empty message is enough. The server excludes the sender by contact ID on every instance, including during replay.
It sends no contact ID to the page. Reconnecting or refreshing the data should not call the operation again.

A stream may replay earlier openings. To distinguish the start of this visit, register
`p.Message<Visit>("visit.started", "order")` and give each visit a fresh, non-secret ID. Before sending
`PageOpened`, call `await context.Live.SendToSelfAsync("order", input.OrderId, new Visit(input.VisitId), cancel)`.
Only the sending contact's authorized tabs following that order receive the marker. Keep the visit ID out of
`PageOpened`. Ignore earlier openings until the marker for this visit arrives. Use the same scope and key for
both messages so that a delayed permission check preserves their order. A separate `SendToContactAsync` message
can arrive later because the contact and scope permissions are checked independently.

`onReset` can mean that the stream is delayed and older messages are still coming. Keep waiting for the marker.
If the marker itself may have fallen outside the replay window, the [sample](../samples/environment/pages/sample.js)
requests one replacement per visit after the opening succeeds. The separate operation checks the same access
and sends only the private marker. An older host can refuse this operation. The page then waits for the original
marker and shows that notices are unavailable in the meantime.

For planned maintenance, use a separate type registered with `p.Broadcast<Maintenance>("maintenance")`. Send it
with `await context.Live.BroadcastAsync(new Maintenance(startsAt), cancel)` from an operation restricted to staff,
a schedule or an authorized incoming event. Use an absolute time and only public information. A broadcast has the
same permission as the stream's signed-in contact or the visitor's one authorized job. Losing that permission also
stops broadcasts. A site gets a single event regardless of how many tabs or API instances serve it.

The [browser client](../src/client/README.md#live-updates) calls `onMessage` on each subscription for site notices.
Use one handler per page and update the same banner if the message repeats. A stream with no position starts at
the reader's current position. An event still in flight can arrive after the page opens. Reconnecting and polling
with a position recover missed messages within the [stream limits](#live-stream). For a banner that must survive
a reset or a later visit, read the current maintenance plan from an operation on `onReady` and `onReset`.

## Other systems

### Incoming calls

A system calls `POST /v1/hooks/{caller}/{event}`. It can send all events of its caller registration and nothing else.

```csharp
var erp = p.Caller("erp", CallerSignIn.ApiKey("x-api-key")).OnSites("customers");
erp.Event<OrderPaid>("order.paid")
    .EventId(input => input.PaymentId)
    .Handle(async (context, input, cancel) =>
    {
        await context.StepAsync("save", (_, stop) => context.AsApplication("payment reported by the ERP system")
            .UpdateAsync("smp_order", input.OrderId, new { Smp_PaidOn = input.PaidOn }, stop), cancel);
        await context.Live.ChangedAsync("order", input.OrderId, cancel);
    });

p.Caller("dataverse", CallerSignIn.ApiKey("x-api-key"))
    .DataverseEvent("order.changed")
    .Handle((context, change, cancel) => context.Live.ChangedAsync("order", change.Row.Id, cancel));

p.Caller("shop", CallerSignIn.HmacSha256(headers =>
    {
        if (!long.TryParse(headers["x-shop-time"], out var time)) return null;
        var signature = Convert.FromHexString(headers["x-shop-signature"].ToString());
        return new SignatureParts(signature, $"{time}.", DateTimeOffset.FromUnixTimeSeconds(time));
    }))
    .Event<OrderPaid>("order.paid")
    // Signed with the body. A delivery header would not do here: this provider does not sign it.
    .EventId(input => input.PaymentId)
    .Handle<ShopPayment>();

public sealed record OrderPaid(Guid OrderId, [StringLength(200, MinimumLength = 1)] string PaymentId, DateOnly PaidOn);

public sealed class ShopPayment : IHandler<EventContext, OrderPaid>
{
    public Task HandleAsync(EventContext context, OrderPaid input, CancellationToken cancellationToken)
    {
        context.Logger.LogInformation("Payment event {Event}", context.EventId);
        return Task.CompletedTask;
    }
}
```

| Sign-in | The caller sends | Settings |
| --- | --- | --- |
| `ApiKey(header)` | A key of at least 32 characters in this header | `KeyHashes` |
| `OAuth()` | A bearer token, signed with RS256 | `Issuer`, `Audience`, `ClientIds` |
| `StandardWebhooks()` | The [Standard Webhooks](https://github.com/standard-webhooks/standard-webhooks) headers | `Secrets` |
| `HmacSha256(read)` | A signature in the format of the caller. Your function finds its parts in the headers. Null or an exception refuses the call | `Secrets` |

- **The answer is 202 with `{ "reference": "…" }`.** A stored event runs like a job, with 5 attempts of
  one hour by default. A duplicate gets the original reference. A suppressed Dataverse change gets a new
  reference without storing an event or starting a job.
- **Event ID.** Name it with `EventId` or `EventIdHeader`. A repeated ID is ignored for 30 days. Standard Webhooks and
  Dataverse webhooks need neither.
- **With `HmacSha256`, an ID header counts only when `SignedPrefix` holds its value.** Otherwise the signed content is the
  ID, and a sender that signs each retry anew starts the handler again.
- A signed message counts once for a caller, even when sent to two events.
- Signatures with a time are refused after 5 minutes.
- `DataverseTableEvent("order.changed", "smp_order")` accepts row webhooks for one table. Use
  `DataverseEvent("order.changed")` to receive changes across tables. `DataverseChange` holds column names. Read the row to get current values.
- `DataverseAction<T>("review", "smp_RequestReview")` receives an [unbound action](guides/integrations.md#custom-apis-and-plug-ins).
  Only keys matching JSON property names of `T` in `InputParameters` are projected. The event ID combines the
  organization, operation (or request), step and exact message name. A new execution has its own ID.
- Both Dataverse registrations require an API key and check the organization against the caller's environment.
  Direct changes by the application users are ignored unless `ignoreOwnChanges: false`. With `ActAs: PortalUser`
  some can still arrive.

| Status | Meaning for the caller |
| --- | --- |
| 202 | Stored now or before, or ignored as a direct change by the application user |
| 400 | The body does not fit, the event ID is missing, or the address has a query |
| 401 | Wrong credential, or unknown caller or event |
| 403 | A Dataverse webhook of another organization |
| 413, 415 | Body too large, or sent with a `Content-Encoding`. The content type is not checked |
| 503 | Too many calls, too many bodies in memory, or no database. Send it again after `Retry-After` |

### Catch-up

Events can get lost. A catch-up reads what has changed in a table since its last run, including deletions. The table
needs change tracking.

```csharp
p.CatchUp("order-changes", "smp_order")
    .Reads("smp_number")
    .Every("*/15 * * * *")
    .Handle(async (context, changes, cancel) =>
    {
        foreach (var id in changes.Changed.Select(row => row.Id).Concat(changes.Deleted))
            await context.Live.ChangedAsync("order", id, cancel);
    });
```

The handler runs once for each page of changes, and `IsLast` marks the last one. The position is saved when the handler
returns, so a page can arrive twice. `FullRead` is true on the first
run and when Dataverse has lost the position: all rows then arrive as changed, and deletions are not named.

### Outgoing calls

```csharp
p.Service("erp", ServiceSignIn.ClientCredentials());
p.Service("contracts", ServiceSignIn.ApiKey("x-api-key"));
p.Service("captcha", ServiceSignIn.None());

p.Job<SendOrder, None>("order.send")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Reads("smp_number")
    .Handle(async (context, input, cancel) =>
    {
        var order = await context.Record.ReadAsync<OrderNumber>(cancel);
        await context.StepAsync("send", async (step, stop) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "orders") { Content = JsonContent.Create(order) };
            request.Headers.Add("Idempotency-Key", step.IdempotencyKey);
            using var answer = await context.Service("erp").SendAsync(request, stop);
            answer.EnsureSuccessStatusCode();
            await context.Webhooks.SendAsync(new OrderSent(input.OrderId), stop);
        }, cancel);
        return None.Value;
    });

public sealed record SendOrder(Guid OrderId);
public sealed record OrderNumber(string Smp_Number);
```

- Sign-ins: `ApiKey(header)`, `ClientCredentials()`, `ManagedIdentity()`, `Handler<T>()` with your `DelegatingHandler`,
  or `None()`. Addresses and secrets are [settings](#services).
- Use relative addresses, and do not dispose the client. Redirects are not followed.
- GET, HEAD and calls with `Idempotency-Key` are repeated twice after a lost connection, a timeout, 408, 429 or 5xx.
- A service that stays unreachable gives `unavailable`, and a job tries again later.
- In a `ReadOnly` operation the handler can only use GET and HEAD.

### Outgoing webhooks

```csharp
p.Webhook<OrderSent>("order.sent");

public sealed record OrderSent(Guid OrderId);
```

`context.Webhooks.SendAsync(payload)` sends to every endpoint in the [settings](#webhook-endpoints) that lists this
type. The body is `{ "type", "timestamp", "data" }` with at most 1 MB, signed in the format of Standard Webhooks. A
status of 2xx counts as received. Otherwise there are up to 10 attempts over about three days. An endpoint that fails 20
times in a row over at least an hour is paused until staff resume it.

## Configuration

Settings come from any source of .NET configuration, in the section `Portaqor`. One portal on one Dataverse needs only
this:

```json
{
  "Portaqor": {
    "Dataverse": { "Url": "https://example.crm.dynamics.com" },
    "Site": {
      "Name": "customers",
      "WebsiteId": "3f0c6a52-8d1b-4f7e-9a34-5b2d7c1e6f80",
      "PermissionModel": "Standard",
      "Issuer": "portal.example.com",
      "Origin": "https://portal.example.com",
      "ClientId": "portaqor",
      "PublicKeys": [ "site.pem" ]
    }
  }
}
```

The connection string of PostgreSQL, `ConnectionStrings:Portaqor`, and every value marked as secret belong in environment
variables or a vault:

```text
ConnectionStrings__Portaqor=Host=…
Portaqor__Services__erp__ClientSecret=…
```

- **An unknown or misspelled setting stops the start**, and so does a service or caller that is configured but not
  registered.
- Times are written as `hh:mm:ss` or `d.hh:mm:ss`. A list can be a single text.
- Secrets are read again when the configuration changes. Every other change needs a restart.

### Environments and sites

Several portals or environments use named lists in place of `Dataverse` and `Site`:

```json
{
  "Portaqor": {
    "Environments": {
      "europe": { "Url": "https://example-eu.crm4.dynamics.com", "Primary": true },
      "america": { "Url": "https://example-us.crm.dynamics.com" }
    },
    "Sites": {
      "customers": {
        "Environment": "europe",
        "WebsiteId": "3f0c6a52-8d1b-4f7e-9a34-5b2d7c1e6f80",
        "PermissionModel": "Standard",
        "Issuer": [ "portal.example.com", "example.powerappsportals.com" ],
        "Origin": "https://portal.example.com",
        "ClientId": "portaqor",
        "PublicKeys": [ "customers.pem", { "File": "customers-next.pem", "ExpiresOn": "2027-06-30" } ]
      },
      "partners": {
        "Environment": "america",
        "WebsiteId": "a1d94b07-2c5e-4e38-8f61-7b0e3d9c5a12",
        "PermissionModel": "Enhanced",
        "Issuer": "partners.example.com",
        "Origin": "https://partners.example.com",
        "ClientId": "portaqor",
        "PublicKeys": "partners.pem"
      }
    }
  }
}
```

| Setting | Default | Effect |
| --- | --- | --- |
| `Dataverse:Url`, `Environments:{name}:Url` | Required | Address of the environment, https and without a path |
| `Dataverse:Name` | `main` | Name of the only environment |
| `Environments:{name}:Primary` | `false` | True on exactly one of several. Staff roles are read there |
| `Site:Name` | Required | Name in the addresses of the API. Not `hooks`. In `Sites` the key is the name |
| `Environment` | The only one | Required with several environments |
| `WebsiteId` | Required | ID of the website record |
| `PermissionModel` | Required | `Standard` or `Enhanced`. A value that does not match the portal [blocks the baseline](architecture.md#authorization) |
| `ActAs` | `Application` | Who asks Dataverse for a contact: the application users, or, with `PortalUser` and only on `Enhanced`, the contact's user. See [enhanced sites](guides/permissions.md#the-permission-model) |
| `Issuer` | Required | Host name that the portal writes into its tokens, without `https://` |
| `Origin` | Required | Address of the pages, without a slash at the end. Https, or http on this machine |
| `ClientId` | Required | Client ID for Portaqor in the portal: 1 to 36 letters, digits or hyphens |
| `PublicKeys` | Required | PEM files with the public key or certificate of the portal, relative to the application. `ExpiresOn` gives the date for a bare key |

Two sites cannot have the same issuer or origin, or the same website ID in one environment. The data model of the site is
detected.

### Database, limits and retention

| Setting | Default | Effect |
| --- | --- | --- |
| `ConnectionStrings:Portaqor` | Required, secret | PostgreSQL database |
| `Database:DirectConnectionString` | The one above, secret | A connection without a pooler, for notifications |
| `Database:AutoUpgrade` | `false` | Updates the database at the start. Only in .NET's `Development` |
| `Limits:BodyKb` | 1024 | Largest JSON of a call |
| `Limits:Duration` | `00:00:30` | Longest operation, unless it has its own `TimeLimit`. Also the longest call of a page that lists, reads, cancels or answers a job |
| `Limits:PerMinute` | 60 | Calls for each contact, operation and instance |
| `Limits:PublicPerAddressPerMinute` | 300 | Public calls of one address on each instance, before anything else |
| `Limits:FailedPublicCall` | `00:00:00.5` | Refused public calls are answered after a multiple of this time |
| `Limits:Evaluator` | `00:00:05` | Longest answer of a custom rule or bot check |
| `Limits:PublicDataversePercent` | 10 | Share of the Dataverse capacity for public work |
| `Limits:PublicCapacityPercent` | 20 | Share of simultaneous calls, streams, temporary files and waiting answers for public work |
| `Decisions:MaxAge` | `00:01:00` | How old cached permissions can be. At most one hour |
| `Retention:Audit` | `180.00:00:00` | How long the audit is kept |
| `Retention:Jobs` | `30.00:00:00` | Finished jobs |
| `Retention:Problems` | `30.00:00:00` | Denied and failed calls |
| `Retention:Deliveries` | `30.00:00:00` | Deliveries of webhooks. One that is still being tried stays |
| `Retention:EventKeys` | `30.00:00:00` | How long a repeated event is recognized |
| `Retention:RequestKeys` | `1.00:00:00` | How long a repeated call gets the first result |
| `Retention:StreamEvents` | `00:10:00` | How long a page can continue its live updates |
| `Retention:TemporaryFiles` | `1.00:00:00` | Longest life of a temporary file. Cannot be longer |
| `Retention:VisitorJobKeys` | `1.00:00:00` | How long a visitor can open a finished job |
| `Paused` | `false` | After a restore: no job, schedule or webhook runs until staff [release](#commands-and-health) the work |

### Proxy

Required when there are public operations or jobs.

| Setting | Default | Effect |
| --- | --- | --- |
| `Proxy:None` | `false` | True: no proxy is in front, and the address of the connection is the one of the client |
| `Proxy:KnownNetworks`, `Proxy:KnownProxies` | Empty | Networks such as `10.20.0.0/16`, or addresses, whose `X-Forwarded-For` is trusted |
| `Proxy:ForwardLimit` | 1 | Number of proxies in a row, at most 10 |

With `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` the service does not start.

### Workers, live updates and files

| Setting | Default | Effect |
| --- | --- | --- |
| `Workers:Count` | 8 | Jobs that run at once on this instance |
| `Workers:Roles` | Both | `Api` answers calls, `Worker` runs jobs |
| `Workers:RunningPerContact` | 2 | Running jobs of one contact |
| `Workers:RunningPerSite` | 75% of all workers | Running jobs of one site. No limit with one site |
| `Workers:RunningPublicPerSite` | 1 | Running jobs of visitors of one site |
| `Workers:UnfinishedPerContact` | 20 | Unfinished jobs of one contact. The next start is `limited` |
| `Workers:UnfinishedPublicPerSite` | 100 | Unfinished jobs of visitors of one site |
| `Live:StreamDuration` | `00:03:20` | A stream ends after this time and the client opens the next one |
| `Live:StreamsPerContact` | 10 | Open streams of one contact on each instance |
| `Live:StreamsPerInstance` | 5000 | Open streams on this instance. With several sites, one site gets at most 75% of them |
| `Live:StreamsPerVisitorAddress` | 3 | Open streams of visitors with one address |
| `Live:TopicsPerStream`, `Live:TopicsPerContact` | 50, 200 | Jobs and scopes that are followed at once, the second by one contact on each instance |
| `Live:SlowReader` | `00:00:10` | How long a write of any answer may wait for its caller, with one second more for each 32 KB (see [large answers](#large-answers)) |
| `Files:MaxMb` | 25 | Largest temporary file |
| `Files:PerContactMb`, `Files:PerSiteMb`, `Files:TotalMb` | 100, 2048, 5120 | Space for temporary files |
| `Files:FilesPerContact` | 20 | Temporary files of one contact, or of all visitors of a site together |
| `Files:RequireScanner` | `false` | True: the service starts only with an `IFileScanner` |
| `Files:Scan` | `00:01:00` | Longest scan of a file |

**Work of systems** (incoming events, catch-ups, outgoing webhooks) takes at most three quarters of the worker slots,
and one source at most half. For about a minute after an instance is lost, its slots still count, so the others can start
more of this work. Limit other jobs with `AtMost`.

### Services

`Portaqor:Services:{name}`, for each registered service:

| Setting | Default | Effect |
| --- | --- | --- |
| `Url` | Required | Base address. Plain http only together with `AllowedNetworks` |
| `AllowedNetworks` | Empty | Private networks that the service can be in |
| `Timeout` | `00:00:30` | For each attempt |
| `MaxParallel` | 16 | Simultaneous calls |
| `MaxResponseMb` | 10 | Largest answer |
| `Key` | Secret | For `ApiKey` |
| `ClientId`, `TokenUrl`, `Scope` | | For `ClientCredentials`. `ManagedIdentity` needs `Scope`, and `ClientId` for a user-assigned identity |
| `ClientSecret`, or `Certificate:File` and `Certificate:KeyFile` | Secret | For `ClientCredentials`, exactly one of them |

### Callers

`Portaqor:Callers:{name}`, for each registered caller:

| Setting | Default | Effect |
| --- | --- | --- |
| `KeyHashes` | | For `ApiKey`: `sha256:` and the SHA-256 of the key in hex. Never the key itself |
| `Secrets` | Secret | For signatures. Standard Webhooks need `whsec_` and Base64 of 24 to 64 bytes |
| `Issuer`, `Audience`, `ClientIds` | | For `OAuth`. All are required |
| `TenantId` | From the issuer | For `OAuth` with Entra ID, when the issuer does not contain it |
| `PublicKeys` | From the issuer | For `OAuth` without access to the issuer |
| `BodyKb` | 1024 | Largest body |
| `PerMinute` | 6000 | Calls for each instance |

All values in `KeyHashes` or `Secrets` are valid at once, so you can replace a credential without an outage. Hash a key
with `printf %s "$KEY" | openssl dgst -sha256`.

Incoming bodies together hold at most 128 MB, and less for senders that are not yet proven. Beyond that the answer is 503.
Behind a proxy set [`Proxy`](#proxy), or all senders count as one address.

### Webhook endpoints

`Portaqor:WebhookEndpoints:{name}`, for each receiver:

| Setting | Default | Effect |
| --- | --- | --- |
| `Url` | Required | Address of the receiver. Plain http only together with `AllowedNetworks` |
| `Types` | Required | Registered webhook types that it receives |
| `Sites` | All | Only events of these sites |
| `Secrets` | Required, secret | `whsec_` and Base64 of 24 to 64 bytes. With several values, each message has a signature for each |
| `AllowedNetworks` | Empty | Private networks that the receiver can be in |
| `Timeout` | `00:00:30` | For each attempt, at most 5 minutes |

```json
{
  "Portaqor": {
    "Services": {
      "erp": {
        "Url": "https://erp.example.com/api/",
        "ClientId": "portaqor",
        "TokenUrl": "https://login.example.com/oauth2/token",
        "Scope": "orders.write",
        "Timeout": "00:00:10"
      },
      "contracts": { "Url": "http://contracts.internal:8080", "AllowedNetworks": "10.20.0.0/16" },
      "captcha": { "Url": "https://captcha.example.com" }
    },
    "Callers": {
      "erp": { "KeyHashes": [ "sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" ] },
      "dataverse": { "KeyHashes": "sha256:60303ae22b998861bce3b28f33eec1be758a213c86c93c076dbe9f558c11c752" },
      "shop": { "PerMinute": 600 }
    },
    "WebhookEndpoints": {
      "warehouse": { "Url": "https://warehouse.example.com/hooks", "Types": [ "order.sent" ], "Sites": [ "customers" ] }
    }
  }
}
```

### Access paths

An access path describes how a contact reaches rows through related tables. `Rule.Path("branch")` uses this one:

```json
{
  "Portaqor": {
    "AccessPaths": {
      "branch": {
        "Target": "smp_case",
        "Steps": [
          {
            "To": "smp_access",
            "Via": "smp_granteecontactid",
            "Where": [
              "statecode = 0",
              "smp_role in [2, 3]",
              "smp_validfrom <= now",
              "smp_validuntil is null or smp_validuntil > now"
            ]
          },
          { "To": "account", "Via": "smp_scopeaccountid", "IncludeDescendants": true },
          { "To": "smp_case", "Via": "smp_accountid" }
        ],
        "Allows": [ "read", "write" ]
      }
    }
  }
}
```

| Setting | Meaning |
| --- | --- |
| `Target` | Table of the rows. The last step must reach it |
| `Steps` | Joins, starting at the contact who is signed in |
| `To` | Table that the step reaches |
| `Via` | A lookup column on either of the two tables, or the name of a many-to-many relationship |
| `From` | Optional. Repeats the table that the path has reached, for readers |
| `Where` | Conditions on the table in `To`. All must hold |
| `IncludeDescendants` | Also the rows below the reached one, in the hierarchy of the table |
| `Allows` | `read`, `create`, `write`, `delete`, `append`, `appendTo` |

A condition compares one column of the table:

| Form | Example |
| --- | --- |
| `=`, `<`, `<=`, `>`, `>=` | `smp_level >= 3`. The last four only for numbers and times |
| `in [ … ]` | `smp_role in [2, 3]` |
| `is null`, `is not null` | `smp_enddate is null` |
| `or`, for the same column | `smp_enddate is null or smp_enddate > now` |

- A value is a number (for a choice its number), a GUID, `'text'`, `true`, `false`, a UTC date or time, or `now`.
- `create` allows new rows below a parent that the path reaches. Name the parent with `Under`.
- A path has at most 15 joins. A hierarchy with more than 900 rows is refused.
- In .NET's `Development`, call `POST /v1/{site}/explain/{operation}` in place of `/operations/` to see which part of the
  rule decided. It runs no handler.

### Staff page

`Portaqor:Admin`, required with `AddAdmin()`:

| Setting | Default | Effect |
| --- | --- | --- |
| `PublicUrl` | Required | Address of the service, without a path. The page is at `/admin` |
| `TenantId`, `ClientId` | Required | App registration in Entra ID |
| `ClientSecret`, or `Certificate:File` and `Certificate:KeyFile` | Secret | Exactly one of them |
| `Authority` | Entra ID of the tenant | Another issuer, for tests |
| `Scopes` | `openid`, `profile` | Requested at the sign-in |
| `TelemetryUrl` | None | Link to your telemetry, with `{trace}` or `{reference}` |
| `AdminRoleId`, `ViewerRoleId` | Roles of Portaqor's solution | IDs of the Dataverse roles for staff, from the [solution](../deploy/dataverse-solution/README.md) |

## Commands and health

The first argument of the host is a command. Settings of the host may stand before it, as `--key=value` or `--key value`.
Without a command, or with `serve`, the host serves. The exit code is 0 for success, 1 for an error and 2 for wrong use.

| Command | Effect |
| --- | --- |
| `upgrade [--service-role NAME]` | Creates or updates Portaqor's tables in a database that exists, and gives the named PostgreSQL role the rights that the service needs |
| `check` | Checks settings, registrations, database and Dataverse, and lists open or public registrations |
| `contact export ID [--dataverse-environment NAME]` | Writes everything that is stored about a contact as JSON |
| `contact erase ID [--dataverse-environment NAME]` | Cancels the jobs of a contact and erases the stored data |
| `work list` | Lists unfinished work after a restore |
| `work release --site NAME --type TYPE` | Lets this work run while `Paused` is set |
| `work discard --site NAME --type TYPE --before TIME` | Ends what this group had before the time, without running it |
| `log detail contact\|operation\|job VALUE [--hours N] [--dataverse-environment NAME]` | Detailed logs for one hour, or up to 24 |
| `log detail end ID` | Ends them early |

A command refuses `--environment` after its name, because the .NET host reads that as its own environment. Run `upgrade`
before a new version: the service does not start with a database that does not fit.

| Address | Answer |
| --- | --- |
| `/health/live` | 200 while the process runs |
| `/health/ready` | 200 after the start and the checks of every environment, or 90 seconds after the start when some environment does not answer; 503 before |
| `/health/dependencies` | 200 or 503, and `{ "dataverse": "available", "postgresql": "unavailable" }`, with `staff-sign-in` when the staff page uses a certificate. Dataverse is unavailable when either application user does not get an answer to `WhoAmI`; throttling is an answer. For monitoring, not for restarts |

## HTTP API

| Call | Purpose |
| --- | --- |
| `POST /v1/{site}/operations/{name}` | Runs an operation. Answers 200 with the result |
| `POST /v1/{site}/jobs/{name}` | Starts a job. Answers 202 with `{ "id": "…" }` |
| `GET /v1/{site}/jobs` | Jobs of the contact as `{ "items": [ … ] }`: unfinished ones and those of the last 24 hours, newest first, at most 50 |
| `GET /v1/{site}/jobs/{id}` | [State](#job-states) of a job |
| `POST /v1/{site}/jobs/{id}/cancel` | Asks a job to stop. The body is `{}`. Answers 202, also when it has ended |
| `POST /v1/{site}/jobs/{id}/input` | Sends `{ "name": "approval", "value": { … } }` to a job. Answers 202, or `conflict` when it has ended |
| `POST /v1/{site}/events` | Opens the [live stream](#live-stream) |
| `POST /v1/hooks/{caller}/{event}` | [Incoming call](#incoming-calls) of a system |

A complete call to the sample host:

```http
POST /v1/customers/operations/case.update HTTP/1.1
Host: api.example.com
Origin: https://portal.example.com
Authorization: Bearer <portal token>
Portaqor-Client: 1.1.0-rc.2
Idempotency-Key: 5f0d8c1e-2b7a-4c93-a6e1-9d3b7f2c8a40
Content-Type: application/json

{ "caseId": "0197a3c2-5b1e-7c44-9d3a-2f6b8e0c1a57", "title": "Broken pump", "description": "No water", "version": "W/\"123\"" }
```

| Header | Needed | Content |
| --- | --- | --- |
| `Authorization` | By contacts | `Bearer` and the token of the portal. Never in the address, a cookie or the body |
| `Portaqor-Client` | Always | Version of the client. The service accepts 1.1.x, 1.0.x and 0.9.x, including pre-releases |
| `Idempotency-Key` | For everything that is not `ReadOnly`, also cancel and input | Contacts: 16 to 128 letters, digits, `-` or `_`. Visitors: 32 random bytes as 43 characters of Base64url |
| `Portaqor-Job-Key` | By visitors, for their job | The idempotency key that started the job. It opens only this job, and never together with a token |
| `Portaqor-Info` | No | [Declared fields](#context) as a JSON object of texts, at most 2 KB. Characters beyond ASCII as `\uXXXX` |

| Request | Rule |
| --- | --- |
| Body | `application/json` in UTF-8. With a file, `multipart/form-data`: the part `input` first, as `application/json`, then `file` |
| Time | The JSON has to arrive within `Limits:Duration`, else 503 |
| Memory | All JSON bodies being read hold at most 64 MB, with smaller shares for one caller and for visitors. Beyond them 429 or 503 |
| Visitors | On `events` and `cancel` at most 4 KB |
| Address | A query string is refused |
| Origin | Only the addresses in `Origin`, without cookies. A wrong origin or unknown site is 403 |
| Unknown names | 401 without a token, 403 with one |
| Answers | `Cache-Control: no-store`. A page can read `Retry-After` and `Content-Disposition` |

### Repeated requests

With an idempotency key the work is done once, however often the call is sent. A key counts for one site, contact and
operation, for 24 hours. A repeated call must have the same fields and the same file.

| The first call | The repeated call gets |
| --- | --- |
| Succeeded | The same result |
| Succeeded, but the result is larger than 64 KB, was a file, or the row is deleted | Status 200 with the code `already_done` |
| Failed before anything could have changed | Its own run: the key is free again |
| Still runs | `in_progress` |
| Failed or stopped after something could have changed | `outcome_unknown`. Nothing is repeated |
| Had other content | `key_reused` |

- For a contact, permission is checked before the stored result is given. For a visitor the rule and the bot check do
  not run again.
- An operation that is not `ReadOnly` goes on when the page disconnects.
- `already_done` has the members of an error: `type`, `title` (`OK`), `status`, `code` and `reference`.

### Errors

Errors have the [problem format](https://www.rfc-editor.org/rfc/rfc9457.html), with the content type
`application/problem+json`:

```json
{
  "type": "about:blank",
  "title": "Bad Request",
  "status": 400,
  "code": "invalid",
  "reference": "7KQ2-M4XD",
  "errors": { "title": [ "This field is required." ] }
}
```

| Status | `code` | Meaning |
| --- | --- | --- |
| 400 | `invalid` | The input or a header does not fit, `errors` then has the messages for each field. Or a plug-in of Dataverse refused the change |
| 401 | `sign_in` | The token is missing, expired or not accepted |
| 403 | `denied` | Not allowed, **or the row does not exist** |
| 409 | `conflict` | The row has changed meanwhile, or the job has ended |
| 409 | `in_progress` | The same request is still running |
| 409 | `outcome_unknown` | The work may be done or not. Read the current state |
| 413 | `too_large` | Body or file too large |
| 415 | `wrong_type` | Content type or file type not accepted |
| 422 | `key_reused` | The idempotency key was used with other content |
| 429 | `limited` | Too many calls. `Retry-After` says when to try again |
| 500 | `failed` | Something went wrong in the handler |
| 503 | `unavailable` | Dataverse, PostgreSQL or a service cannot answer, or Dataverse gets more calls than it takes. With `Retry-After` the same request can be sent again |

The page gets no text of an exception or of Dataverse. Staff find it with the reference.

An instance with no memory for another connection answers it with `503` and `Retry-After`, without CORS headers, and
closes it. The request has not run.

### Live stream

`POST /v1/{site}/events` lists what to follow, at most 50 jobs and scopes together:

```json
{
  "jobs": [ "0197a3c2-5b1e-7c44-9d3a-2f6b8e0c1a57" ],
  "scopes": [ { "name": "case", "key": "0197a3c2-77d0-7e02-b1c4-90e5d2a8f613" } ],
  "after": null
}
```

The `id` of an event is its position. `after` is the last one that the page has seen; without it the stream starts now.
A signed-in page can send empty job and scope lists to follow only contact messages and site broadcasts.
A visitor follows exactly one job, with its key, and no scope. An allowed visitor job also receives site broadcasts.
The answer is a stream of [server-sent
events](https://html.spec.whatwg.org/multipage/server-sent-events.html).

| Event | Data | Meaning |
| --- | --- | --- |
| `ready` | `refused` | From now on every change arrives. Read the current state. `refused` has the places of topics that are not allowed, jobs first |
| `reset` | `reason`: `position` or `delayed` | Events may be missing. Read the current state |
| `job` | `id`, `state`, `version`, `percent`, `step` | A job has changed. Ignore an older `version` |
| `changed` | `scope`, `key` | The row has changed. Read it |
| `state` | `name`, `scope`, `key` | Shared state has changed. Read it |
| `message` | `type`, `scope`, `key`, `data` | A registered message. Contact messages and site broadcasts omit `scope` and `key` |
| `end` | `reason`: `time`, `permission` or `restart` | The stream ends. Open the next one with the last position |

A comment `: alive` comes every 15 seconds. Events can arrive twice and are kept for 10 minutes; with an older `after`
the stream starts with `reset`. Access is checked again
about every 30 seconds. With `Accept: application/json` the answer comes at once, for proxies that hold streams back:

```json
{
  "events": [
    { "id": "…", "event": "changed", "data": { "scope": "case", "key": "0197a3c2-77d0-7e02-b1c4-90e5d2a8f613" } }
  ],
  "position": "…",
  "reset": null,
  "refused": []
}
```

## Large answers

An answer stays in memory until the caller has taken it, so every answer is bounded, also those of your own endpoints.
Give an instance at least 1 GiB.

| Limit | What happens |
| --- | --- |
| A write waits longer than `Live:SlowReader`, plus 1 second for each 32 KB, or a large answer is taken below 32 KB a second | The request is broken off |
| A contact or network of addresses holds more than 8 MB, all callers half of the runtime's memory, or all visitors `Limits:PublicCapacityPercent` of that half | A query gets 503 `unavailable` with `Retry-After`. A command that has run gets 200 `already_done`: read the record again |
| Errors | At most 50 fields, each with 10 messages of 500 characters |

A proxy in front must take an answer no faster than the caller does (see [deploy](../deploy/README.md)).

## Versions

| Part | Promise |
| --- | --- |
| HTTP API | Within `v1` fields are only added. The server accepts the current and the previous version of the browser client |
| .NET API | Semantic versioning from 1.0. `tests/Portaqor.Tests/PublicApi.txt` lists all public types and members |
| Database | One version can run beside the next during an upgrade |
| Stored jobs | A new version can read jobs that the previous one has stored |
| Configuration | A renamed setting works for one more version, with a warning at the start and in `check`. Both names at once are an error |
