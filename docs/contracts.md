# API and extension contract

Use this reference to connect a page, a .NET handler and the settings that control it.

| Task | Start here |
| --- | --- |
| Choose what to share or keep | [Privacy, security and behavior by feature](guides/personal-data.md#choose-policies-for-your-application) |
| Register a backend | [Host](#host), [operations](#operations), [input validation](#input-and-result) |
| Decide who can access data | [Rules](#rules), [rows and values](#rows-and-values), [public operations](#public-operations) |
| Run background work | [Jobs](#jobs), [waiting for input](#waiting-for-input), [schedules](#schedules) |
| Work with attachments or open pages | [Files](#files), [live updates](#live-updates) |
| Connect another system | [Incoming events](#incoming-calls), [catch-up](#catch-up), [outgoing calls](#outgoing-calls), [webhooks](#outgoing-webhooks) |
| Run the service | [Configuration](#configuration), [commands and health](#commands-and-health) |
| Call the API | [Browser client](../src/client/README.md), [HTTP API](#http-api), [errors](#errors) |

The examples use invented tables with the prefix `smp_`. Put registrations starting with `p.` inside your
module's `Register` method and declare the supporting types outside it.

## Host

This `Program.cs` uses separate managed identities for pages and jobs. Configure the client IDs in
`Identities:Pages` and `Identities:Jobs`, then supply the [site and database settings](#configuration).
For the credential overloads, reference `Azure.Identity` and add
`<PortaqorAzureCredentials>true</PortaqorAzureCredentials>` to the host project's `PropertyGroup`.
This compiles the adapter into your host. A host that supplies its own token provider needs neither setting
nor Azure package. The [installation guide](guides/installation.md) covers the rest of the deployment.

```csharp
using Azure.Identity;
using Portaqor;

var builder = WebApplication.CreateBuilder(args);
var ids = builder.Configuration.GetSection("Identities");
var pages = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(ids["Pages"]));
var jobs = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(ids["Jobs"]));

builder.AddPortaqor(p =>
{
    p.DataverseToken(pages, jobs);
    p.Add<CaseModule>();
});

var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);
```

| Call | Meaning |
| --- | --- |
| `AddPortaqor` | Call once. Register handlers here or in modules |
| `DataverseToken` | Required once. With `PortaqorAzureCredentials` enabled, pass one Azure `TokenCredential` for both purposes, separate credentials for pages and jobs or a function that selects one by `DataversePurpose`. Portaqor requests the scope of each environment and caches each token until shortly before expiry. A custom token provider can use `request.Scope` |
| `Add<TModule>()` | Calls `Register` on an `IPortaqorModule` with a parameterless constructor |
| `Services` | The services of the host, for your own classes |
| `StartCheck<T>()` or `StartCheck<T>(timeout)` | Runs your own [check at the start](#check-your-own-settings) and in the command `check` |
| `AddAdmin()` | Adds the staff page at `/admin`, from the package `Portaqor.Admin`. Needs the settings [`Admin`](#staff-page) |
| `MapPortaqor` | Maps the [HTTP API](#http-api) and health endpoints |
| `RunPortaqorAsync` | Runs a [command](#commands-and-health), or serves until shutdown |

`Purpose` is `Pages` or `Jobs`. Separate application users keep large jobs from consuming the pages'
per-user request limits.

### Check your own settings

A mistake in a setting of your application should stop the start, as a mistake in a setting of Portaqor does:

```csharp
p.StartCheck<ArchiveCheck>();

public sealed class ArchiveCheck(IConfiguration settings) : IStartCheck
{
    public async Task CheckAsync(StartCheckReport report, CancellationToken cancellationToken)
    {
        if (settings["Archive:Folder"] is not { Length: > 0 } folder) report.Error("Archive:Folder is required.");
        else if (!Directory.Exists(folder)) report.Waiting("The folder of the archive is not there yet.");
        else if (!File.Exists(Path.Combine(folder, "index"))) report.Warning("The archive has no index, so a search reads every file.");
        await Task.CompletedTask;
    }
}
```

| Report | At the start | In the command `check` |
| --- | --- | --- |
| `Error` | The host does not start | `error:` and exit code 1 |
| `Warning` | Logged | `warning:` |
| `Waiting` | The process runs but is not ready and serves no calls. The check runs again every five seconds until it no longer waits | `error:` and exit code 1 |

- Each text starts with the name of the class. Put no secrets into it.
- The check gets its dependencies from a scope of its own. It can run several times and must not change anything.
- An exception stops the start, except `ErrorCode.Unavailable`, which counts as `Waiting` like a check that takes more than 30 seconds by default.
  To give a check a different deadline, use `p.StartCheck<MyCheck>(TimeSpan.FromSeconds(10))`. The limit is one second to ten minutes.
  Honour the cancellation token. The host can stop waiting, but it cannot interrupt your code.

### Register a module

This module updates a case, checks the account lookup and tells other authorized pages to refresh.
The `UpdateCase` input includes `accountId`, which can be null. The [sample host](#editing-and-deleting-a-case)
has its own `case.update` contract with a description instead.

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

Only registered endpoints are available. Startup validates registrations and settings together. Use 1 to 63
characters for operation, job, site and other registration names. Start with a lowercase letter or digit.
The remaining characters may also include `.` and `-`.

### Verify a portal identity

To verify a [Power Pages ID token](guides/implicit-grant.md) in your own ASP.NET Core endpoint,
inject `IPortalIdentityVerifier` from `AddPortaqor`. Choose the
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

An operation returns its result in the HTTP response. For work that can outlast the request, use a
[job](#jobs). After `p.Operation<TInput, TResult>(name)`, choose the target that determines which data
the handler can use.

| First step | Handler gets | Checked |
| --- | --- | --- |
| `OnRecord(table, input => id, privilege)` | `context.Record` | The row that the page names |
| `OnRecord(table, privilege)` | `context.Record` | The row that a [custom rule](#custom-rules) finds, for example by number and postcode |
| `OnList(table)` | `context.List` | Every query gets the permission filter |
| `OnCreate(table)` | `context.NewRecords` | Every new row |
| `WithoutRecord(reason)` | None of these | Only the rule about the caller. The reason is for reviewers |

Call `Allow` and the other options in any order. Finish with `Handle`.

| Method | Meaning |
| --- | --- |
| `Allow(rule)` | Required. The [rule](#rules) |
| `Reads(columns)` | Columns that the handler can read, filter and sort by. The caller then also needs Read |
| `ReadsFrom(table, columns)` | Columns of a joined table. Rows of that table are **not** checked: every caller of the operation sees these columns |
| `Writes(columns)` | Columns that the handler can write |
| `Lookup(column, table, id, rule)` | A lookup that the handler can write. The linked row is checked too. With `id` only this row or null can be written |
| `Links(relationship, table, id, rule)` | The same for a many-to-many relationship, used with `LinkAsync` and `UnlinkAsync` |
| `ChangesAccess(columns)` | Required when a column or relationship you change affects access |
| `DeletesChildRows()` | Needed when deleting the row also deletes other rows |
| `ExpectsVersion(input => version)` | The call is a `conflict` when the row has changed since the page read this version. Null or empty skips the check. Use an input field marked `[Required]` to require a version |
| `RequiresAlso(privileges)` | The caller also needs these rights on the row, or on every row of a list. The handler gets nothing from them. See [reading for editors](guides/permissions.md#read-only-for-people-who-may-write) |
| `ReadOnly()` | The handler changes nothing and needs no idempotency key. It can send a service only GET, HEAD and [marked questions](#questions-by-post). Signed-in calls can run without PostgreSQL unless you use `RequireAudit` |
| `KeepResultFor(lifetime)` | Store an answer to a write for a shorter period than its request key. Available on operations and file registrations. The host can set an upper bound with `p.LimitResultRetention(maximum)` |
| `LimitAuditNotes(maxNotes, maxCharacters)` | Restrict optional notes for this operation, job or file registration. The stricter value of each host and registration limit applies. Set `maxNotes` to zero to suppress notes |
| `DiscardResult()` | Store only that the call succeeded. Without this, the result of an operation that writes is [kept for a retry](guides/personal-data.md#results-of-operations). `KeepResult()` is the exception when the host calls `p.DiscardResults()` |
| `AcceptsFile(maxMb, extensions)` | The call needs one file, found in `context.File` |
| `FailureDisclosure(policy)` | Choose which [failure information](#operations) a page may receive |
| `InspectFiles(options)` | Require a scanner, shorten the time for a scan or check, or hide its refusal text [for one registration](guides/files.md#check-uploads) |
| `ChecksFile<T>()` | Your class decides [whether the file fits](guides/files.md#check-uploads) this call. A refusal is `invalid` before the handler runs or the job exists |
| `OnSites(sites)` | Only on these sites. Default: all |
| `Limits(bodyKb, perMinute)` | Default: 1024 KB without a file, and 60 calls a minute for each contact on each instance |
| `Exclusive(name, key, whenBusy)` | [Only one piece of work at a time](#work-that-must-not-overlap) for each key, together with everything else that uses the same name. Not with `ReadOnly` |
| `TimeLimit(time)` | Default: 30 seconds, and 10 minutes for upload, replace and download of [files](#files) and for starting a job with a file. At most one day |
| `MaxDecisionAge(time)` | How old roles, permissions and [positive record checks](guides/permissions.md#how-long-permissions-last) can be. The default is 60 seconds. Zero always asks. At most one hour. For a job it also counts while it runs and when somebody reads, follows, cancels or answers it |
| `SharesRecordCheck()` | An operation on a named ID may [reuse its positive check](guides/permissions.md#how-long-permissions-last) even for Write. Exposes only the record ID and table. Forbids Dataverse writes, message execution and token access. Shared state and other effects still use a request key |
| `MaxRecordAge(time)` | Tightens only the age of successful record checks on operations, jobs and file registrations, from zero to one hour. Zero asks for the record on every check. The shorter of this, `MaxDecisionAge` and `Decisions:MaxRecordAge` applies |
| `RequireAudit()` | The audit entry is stored before the work, and if that fails nothing runs. Without this it is stored with the result |
| `Logs(input => fields)` | Fields of the input for detailed logs. Without it, none |
| `Public(limits, reference)`, `BotCheck<T>(answer)` | See [public operations](#public-operations) |

`Lookup` and `Links` require Append To on the changed row and Append on both the new and previous linked
rows. They inherit the operation's rule unless you specify another. See the [additional requirements for
Enhanced sites](guides/permissions.md#table-permission-rights).

Pass a lambda to `Handle` or use `Handle<THandler>()` with a class implementing
`IHandler<TContext, TInput, TResult>`. Handlers, rules and bot checks can take services through their
constructors. Portaqor registers those classes with dependency injection for you.

### Input and result

Inputs and results use camelCase JSON properties. Enums serialize as strings.

- Constructor parameters without a default are required. A nullable parameter can accept an explicit
  `null` and still require the field to be present. Give it a default if the caller may omit it.
- Page requests and [typed plug-in events](#dataverse-plug-in-events) reject unknown, repeated or mistyped fields,
  nulls for non-nullable fields, empty GUIDs and U+0000. Ordinary `Event<T>` bodies and stored input ignore
  unknown fields. The other checks still apply.
- Data annotations and `IValidatableObject` checks also apply to nested types.
- Declare every field. Using `object`, `JsonElement`, `JsonNode` or extension data prevents startup.
- `None` as input or result is `{}`. `OutgoingFile` as result sends a file, always as a download.

Throw an exception to reject a request. Use `InvalidField` for a message the page can show beside a field,
or `InvalidFields` with a dictionary to report several at once: up to 50 fields with 10 messages of 500 characters each.
Staff read the messages too, with `[entered value]` in place of each value that a message repeats from the input or from an answer to a waiting job.
Numbers and dates count in other formats too. A single digit or letter and a short word such as `no` stay. The host log gets only the names of the fields. Keep internal details and data from other places out of these messages. Other exception messages stay on the server. A job that throws one ends, and the page finds the
messages in `fields` of the [job state](#job-states).

Give the page a `Reason` when it has to decide something, and `Details` with the data for its own texts:

```csharp
p.Operation<CloseLines, None>("order.close-lines")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Handle((_, input, _) => throw new PortaqorException(ErrorCode.Conflict, "Some lines are closed already.")
    {
        Reason = "lines_closed",
        Details = new { input.LineIds }
    });

public sealed record CloseLines(Guid OrderId, Guid[] LineIds);
```

A 4xx answer then has `"reason": "lines_closed"` and `"details": { "lineIds": [ … ] }` beside its `code`. `PermanentJobException` has both too, and
the [job state](#job-states) shows them. A reason has up to 100 letters, digits, `_`, `-` and dots. Details above 4 KB of JSON are
replaced by `"detailsOmitted": true`. Everybody who may see the job sees them. HTTP 5xx responses omit both fields.

Choose a disclosure policy per operation, job or files registration. The default is `FailureDisclosure.Full`.
Use `.FailureDisclosure(FailureDisclosure.ReasonOnly)` to keep the machine-readable reason and leave out
details, field errors, job messages and individual item failures. With `FailureDisclosure.CodeOnly` the reason
is also omitted. The status, code, reference and retry instructions remain. A partial success still has that state.
Restricted jobs withhold the omitted handler failure data from new timeline entries and stored item failures.
Changing the policy also filters job answers about earlier failures. It does not erase older records.
Keep secrets out of exceptions under every policy. A test double retains the original exception for diagnosis.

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
| `CreatedAt` | In a job: when it was started. The same in every attempt |
| `Information` | Fields that the page has sent. **Not trusted** |
| `Logger` | Adds site, originator, operation, job and reference to each line |
| `Jobs`, `Live`, `State`, `Webhooks` | See [jobs](#jobs), [live updates](#live-updates) and [webhooks](#outgoing-webhooks) |
| `Access` | `ClearContactAsync` and `ClearSiteAsync` forget cached permissions on every instance |
| `Contacts` | `DescribeAsync(ids)` reads the [registered columns](#names-of-contacts) of contacts, **without a permission check** |
| `Service(name)` | An `HttpClient` for a registered [service](#outgoing-calls) |
| `AsApplication(reason)` | Dataverse with all rights of the application user and **without a permission check**. Each use is logged |
| `DiscardResult()` | An operation handler can omit the response from storage for this call. The original caller still gets the answer |
| `AddAuditNote(text)` | Adds a line to the audit. Use no names or other personal data. By default an entry keeps 20 notes of 500 characters. A longer one ends in `[cut]`, and a last line counts the notes that were left out |

Portaqor commits changes from `Jobs`, `Live`, `State` and `Webhooks` with the operation result. They are
discarded if the operation fails. The exceptions are `State.TrySetAsync` and `State.UpdateAsync`, which take effect immediately.
Dataverse and external service calls are [outside that transaction](architecture.md).

`Information` holds only declared fields, checked for length and pattern. GUIDs in a value become `{id}` unless you set
`mayContainIds: true`. `StampOriginator` fills columns on every write of the table, over what the handler passes: a lookup
gets the contact, a text column a value such as `contact:{id}` or `system:erp`. When a table permission uses the
`onUpdate` column, checked updates of the table are denied.

```csharp
p.AdditionalInformation("page", maxLength: 200, pattern: "/[a-z0-9/-]*");
p.StampOriginator("smp_case", onCreate: "smp_requestedbyid", onUpdate: "smp_lastchangedbyid");
```

For unit tests, run your registrations in an [`EngineDouble`](#engine-double). You can also derive from the context classes and
`AccessQuestion`: their members are virtual.

### Names of contacts

Register the columns once, then `Contacts.DescribeAsync(ids, cancel)` turns contact IDs into rows with these columns.
See the [example](guides/presence.md#show-who-is-there).

```csharp
p.ContactCards("fullname");
```

- Portaqor reads them as the application user and checks **no permission**. Your handler decides which IDs it asks for and what
  the caller may see. `check` names the columns that every handler can read.
- One call takes up to 5,000 contacts of the environment. Contacts that are not in memory are read with one request for each 400.
  Use [ContactCardOptions](guides/presence.md#show-who-is-there) to lower these limits or turn off caching.
  Passing a maximum age before the cancellation token in `DescribeAsync` requests fresher cards. Zero forces a refresh.
- Missing and inactive contacts are omitted by default. Dataverse filters inactive contacts even when
  `statecode` is absent from the registration. Set `IncludeInactive = true` to include their cards.
- Values stay in the memory of each instance, about 10,000 contacts for each environment, and never reach PostgreSQL. They are at most
  5 minutes old. `p.ContactCards(TimeSpan.FromMinutes(1), "fullname")` changes this, from one second to one hour.
- `contact erase`, `Access.ClearContactAsync` and `Access.ClearSiteAsync` remove them on every instance, and so does a change of
  `statecode` or any registered column through Portaqor. For changes made elsewhere, call `ClearContactAsync` from a [Dataverse webhook](#incoming-calls) or wait for the age.

## Rules

Choose a row rule to restrict which records a caller can access. A caller rule decides who may invoke
the handler. **A caller rule alone leaves every row open to anyone who passes it.** For example,
`Rule.All(Rule.Roles("Manager"), Rule.Baseline())` requires both the role and the portal's table permissions.

| Rule | About | Allows |
| --- | --- | --- |
| `Rule.Baseline()` | Rows | What the web roles and table permissions of the portal allow |
| `Rule.Path(name)` | Rows | Rows that a configured [access path](#access-paths) reaches from the contact |
| `Rule.Custom<T>(decidesBy)` | Rows or caller | What your own code allows |
| `Rule.Advised<T>(rule, decidesBy)` | Rows or caller | Your decision after an [optional rule check](#optional-rule-checks) |
| `Rule.Where(conditions)` | Rows | Rows that fit all [conditions](#conditions-on-rows). Says nothing about the caller |
| `Rule.WhereRow<T>(table, id, conditions)` | Another row | A call whose input names a row that fits all conditions. Says nothing about the caller |
| `Rule.MayCreate<T>(table, values)`, `Rule.MayCreate(table, lookup)` | Rows or caller | A contact who [may create this row](#ask-whether-a-row-may-be-created) by the table permissions |
| `Rule.Roles(names)` | Caller | A contact with one of these web roles on this site |
| `Rule.SignedIn()` | Caller | Every signed-in, active contact |
| `Rule.Systems()` | Caller | Registered systems and schedules |
| `Rule.Callers("plugin", "reviews")` | Caller | Incoming systems with one of these exact names. Excludes schedules, contacts and visitors |
| `Rule.Owner()` | Caller | Only for watching, cancelling and answering a job: who has started it and still passes its start rule |
| `Rule.All(rules)` | Both | What every part allows |
| `Rule.Any(rules)` | Both | What at least one part allows |

- Rules cannot be negated. A check that cannot be evaluated denies access.
- Run [`check`](#commands-and-health) to find registrations that grant access to every row.
- On an `Enhanced` site the contact's Dataverse user must be allowed too
  ([how](guides/permissions.md#the-permission-model)).

### Conditions on rows

`Rule.Where` allows only rows in a certain state. It works for operations, jobs, scopes, files and lists. The condition is
part of the query that reads the row, so it needs no request of its own. Write it like a
[condition of an access path](#access-paths).

```csharp
p.Operation<RenameCase, None>("case.rename")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
    .Allow(Rule.All(Rule.Baseline(), Rule.Where("statuscode in [1, 2]")))
    .Writes("smp_title")
    .Handle(async (context, input, cancel) =>
    {
        await context.Record.UpdateAsync(new { Smp_Title = input.Title }, cancel);
        return None.Value;
    });

p.Operation<AddComment, None>("comment.add")
    .OnCreate("smp_comment")
    .Under("smp_caseid", "smp_case", input => input.CaseId)
    .Allow(Rule.All(Rule.Baseline(), Rule.WhereRow<AddComment>("smp_case", input => input.CaseId, "statuscode = 1")))
    .Writes("smp_name")
    .Handle(async (context, input, cancel) =>
    {
        await context.NewRecords.CreateAsync(new { Smp_Name = input.Text }, cancel);
        return None.Value;
    });

public sealed record RenameCase(Guid CaseId, [StringLength(200)] string Title);
public sealed record AddComment(Guid CaseId, [StringLength(200)] string Text);
```

- Both say nothing about the caller. Startup fails unless a rule about the caller stands beside them in `Rule.All`.
- `Rule.Where` judges the row as it is stored. So an operation for open cases can close one, and none can open a closed
  case for itself.
- `Rule.WhereRow` reads the other row as the application, once in each check. An empty ID and a missing row refuse.
- A linked row that uses the rule of the registration needs a rule of its own, because the condition is about the first row.
- Startup checks tables, columns and values. When Dataverse is not reachable, the page gets `unavailable`.

### Ask whether a row may be created

A handler that creates a row [as the application](guides/permissions.md#write-a-row-the-contact-cannot-access-in-power-pages)
can first require that the contact could create it on the portal.

```csharp
p.Job<ExportCase, None>("case.export")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read)
    .Allow(Rule.All(Rule.Baseline(), Rule.MayCreate("smp_comment", "smp_caseid")))
    .StartableByPages()
    .Handle((_, _, _) => Task.FromResult(None.Value));

public sealed record ExportCase(Guid CaseId);
```

- `Rule.MayCreate(table, lookup)` is about a new row whose lookup leads to the row of the registration. It also works for scopes and `Watch`.
- `Rule.MayCreate<ExportCase>("smp_comment", input => new { smp_caseid = input.CaseId })` takes the columns from the input. Name
  every column that a permission depends on. An ID is enough for a lookup to one table, otherwise use a `RowReference`.
- In a custom rule call `question.MayCreateAsync(table, values, cancel)`. It uses the same caller and
  `MaxDecisionAge` as the rule, including when a scope requires a fresh check.
- When a job uses `Rule.WhereRow<T>` or `Rule.MayCreate<T>` in `Allow`, `Rule.Owner()` checks it again
  with that job's stored input when the contact watches, cancels or answers the job.

The answer is the one of a create by the contact, in both permission models: with parent permissions, Append and Append To, and
every web role. It is always no for visitors, systems and schedules. The rule only answers. It creates nothing and gives the handler no right.

### Custom rules

Implement `IAccessEvaluator` when the decision depends on application logic. Here the contracts service
must confirm that this contact can read this contract. Register the [service](#outgoing-calls) and its
[connection settings](#services) in the host.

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

- Any other answer or an exception denies. Answers are not cached.
- No answer within 5 seconds (`Limits:Evaluator`), a `TimeoutException` or a cancelled task means that nobody can
  tell. Nothing is allowed, the page gets `unavailable`, and an open scope waits for the next check instead of ending.
- `Input` is the validated input, `Changes` the new values. Name in `decidesBy` every column that the rule looks at.
- A rule can be asked again, for a running job or a followed row.
- When Dataverse or a service is not reachable, the page gets `unavailable`.

#### Test an evaluator

An answer shows its `Kind`, `RecordIds` and `Reason`, so a unit test can check a rule without a host. Build the rows
that a rule or handler reads with `Row.Create`. Give a choice as its number, a date and time as `DateTimeOffset` and a column
with only a date as `DateOnly`. A row from Dataverse also has its primary key as a column, so add `smp_caseid` if your code reads it.

You can also create a `PortalIdentity` for a test double of `IPortalIdentityVerifier`, and read the `Roles` and `Contacts` of
a `LiveAudience` that your handler sent.

```csharp
public sealed class RegionRule : IAccessEvaluator
{
    public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) =>
        Task.FromResult(Decide(question.RecordId is { } id ? [id] : []));

    public static AccessAnswer Decide(params Guid[] rows) =>
        rows is [] ? AccessAnswer.Deny("No region.") : AccessAnswer.AllowOnly(rows);

    public static bool IsOpen(Row row) => row.Get<int?>("statuscode") == 1;
}

public static class RegionRuleTests
{
    public static void Run()
    {
        var id = Guid.NewGuid();
        var answer = RegionRule.Decide(id);
        if (answer.Kind != AccessAnswerKind.AllowOnly || !answer.RecordIds.Contains(id)) throw new InvalidOperationException("One row expected.");
        if (RegionRule.Decide() is not { Kind: AccessAnswerKind.Deny, Reason: "No region." }) throw new InvalidOperationException("A refusal expected.");

        var row = Row.Create("smp_case", id, new Dictionary<string, object?> { ["statuscode"] = 1 });
        if (!RegionRule.IsOpen(row)) throw new InvalidOperationException("An open case expected.");
    }
}
```

`PortaqorException.Fields` holds the messages of `InvalidField` and `InvalidFields` in the same way.

### Optional rule checks

`Rule.Advised<T>(Rule.Baseline())` gives an `IAccessEvaluator` the result of a portal permission check. You can also
check one `Rule.Path(name)` or `Rule.Roles(names)`. Combine the resulting rule with others using `All` or `Any`.
Only an active contact reaches this evaluator. Jobs and live subscriptions check the contact again when they reauthorize.

`AccessQuestion` gives you the contact in `Originator.ContactId`, the site, the requested privileges and the target.
`WebRoles` and `Authorization.Roles` now omit ambiguous names. If active roles on the site differ only in case or
surrounding spaces, none of those names count. `Rule.Roles` requires the exact name of a unique active role.
Table permissions still use role IDs.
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

The checked APIs restrict the handler to authorized rows and declared columns. Access outside that scope
throws and the page gets `failed`. **`AsApplication` bypasses the caller's permissions** and logs the reason
you supply. Use it only when your code enforces the necessary restrictions.

| Class | Members |
| --- | --- |
| `context.Record` | `Id`, `Table`, `Version`, `ReadAsync<T>`, `UpdateAsync`, `DeleteAsync`, `LinkAsync`, `UnlinkAsync`. Removing a link that does not exist succeeds |
| `context.List` | `QueryAsync<T>` for a page of rows, `QueryAllAsync<T>` for all, page after page |
| `context.NewRecords` | `CreateAsync`, `CreateManyAsync`, both also with [chosen IDs](#choose-the-id-of-a-new-row) |
| `context.AsApplication(reason)` | The same for every table, and `UpsertAsync`, `UpdateManyAsync`, `UpsertManyAsync`, `ExecuteAsync` for actions, `Url` and `GetTokenAsync` for Microsoft's SDK |

**Reading.** Each property of the type is a column, named by `[JsonPropertyName]` or in lower case. Use one type for
the row and another for the page.

| Name | Content |
| --- | --- |
| `smp_title` | The value. A lookup is a `Guid` or `RowReference`, a choice an `int` or enum |
| `smp_status@label` | The text of a choice, or the name of a linked row. A linked name needs `ReadsFrom` with the name column of that table |
| `customer.name` | A column of a joined table, by the alias in the query |
| `@version` | The version of the row, for `ExpectsVersion` |

Mark non-column properties with `[JsonIgnore]`. With `Row`, read values by name using `row.Get<string>("smp_title")`.

**Writing.** Give an object or a dictionary with the columns to change. A null clears a column. Values: text, yes/no,
numbers, `Guid`, `RowReference`, `DateTimeOffset`, `DateOnly`, enums, and `int[]` for several choices. A date-and-time
column takes a `DateTimeOffset`, a *Date only* column a `DateOnly`.

`context.Record.UpdateAsync` checks permission before and after the change. A change by somebody else in
between ends the call as `conflict`.

The contact's sign-in columns are not read or written, also not by `AsApplication`. Its `ExecuteAsync` and `GetTokenAsync`
are limited only by the application user's security roles. Tables with web roles, permissions, invitations and site
settings cannot be registered or joined. `systemuser` and `team` can only be joined, for the name.

### Update a related row as the application

Suppose a customer can request a review of a case they can read. Only staff can see its internal parent.
The page sends the child's ID. The handler takes the parent from a lookup that only trusted staff can set
and writes a fixed flag.

This example extends `smp_case` with two columns beyond the [Docker sample](../samples/environment/mirage/model.mjs).
Use `smp_parentcaseid` for a lookup to another `smp_case` and `smp_urgent` for a Yes/No column.
Set the lookup on the child and keep both columns out of portal forms and the portal Web API field list.
If you use different logical names, update both the registration and the handler.

```csharp
p.Operation<Review, None>("case.review").OnRecord("smp_case", input => input.Id, Privilege.Read)
    .Allow(Rule.Baseline()).Reads("smp_parentcaseid").RequireAudit()
    .Handle(async (context, _, stop) =>
    {
        var row = await context.Record.ReadAsync<Row>(stop);
        if (row.Get<Guid?>("smp_parentcaseid") is not { } parent)
            throw new PortaqorException(ErrorCode.Denied, "This case has no internal parent.");
        await context.AsApplication("request review of the linked internal case")
            .UpdateAsync("smp_case", parent, new { smp_urgent = true }, stop);
        return None.Value;
    });

public sealed record Review(Guid Id);
```

For your own authorization policy, replace `Rule.Baseline()` with [`Rule.Custom<Owner>()`](#custom-rules).
The signed-in contact must still be active. Have the evaluator verify the contact's relationship to the
requested case and grant only that ID. A rule or bot check can read through `question.AsApplication`.
Dataverse writes, actions and token requests during a check throw `InvalidOperationException`.

The application user needs permission to update the parent. This update uses its rights, so keep the table,
target selection and changed fields under server control. Never accept a parent ID or a bag of changes
from the page. The [working module and tests](../tests/Portaqor.IntegrationTests/Tether/ApplicationUpdateTests.cs)
cover both rules, rejected requests and retries with the same idempotency key.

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

For an account case or an order import, [`account.list`](../samples/Sample.Host/Orders/OrderModule.cs) returns up to
100 readable accounts. Send an optional `search` of up to 50 characters to match part of the name. Keep the same
search and send `nextToken` as `page` for the next results. Each write checks permission on the selected account.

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

The result includes only rows matching both your query and the permission filter. If the contact cannot
access any matching row, the page is empty. The joined account name is visible to every caller who can
read the case because `ReadsFrom` does not check the account's row permissions.

- A page has 50 rows by default and at most 500. `NextToken` lasts 24 hours and works for the same caller and query.
- `FetchQuery.Parse` takes only an interpolated text, and a value can only be the value of a condition. There is also a
  builder: `FetchQuery.From("smp_case").Select("smp_title").Where("smp_priority", Comparison.In, 2, 3).OrderBy("createdon")`.
- Possible: `attribute`, `order`, `filter`, `condition`, `value`, and `link-entity` with `inner`, `outer`, `any` or
  `not any`. The attributes `intersect` and `visible`, which Dataverse tools write for a many-to-many relationship, can be
  `true` or `false` and change nothing.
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

#### Choose the ID of a new row

A worker can be lost after Dataverse stored a row and before the step was saved. The step then runs again. Give the row
an ID that is the same in every attempt, and there is still only one row:

```csharp
p.Job<OpenTracking, Tracked>("order.track")
    .OnCreate("smp_tracking")
    .Allow(Rule.Baseline())
    .Writes("smp_name")
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
        new Tracked(await context.StepAsync("tracking-row", (_, stop) =>
            context.NewRecords.CreateAsync(context.StepId("tracking-row"), new { Smp_Name = input.Name }, stop), cancel)));

public sealed record OpenTracking([StringLength(100, MinimumLength = 1)] string Name);
public sealed record Tracked(Guid Id);
```

`context.StepId(name)` makes the ID from the job and the name. You can also choose any other ID. For many rows, pass a
list of `RowCreate(id, values)` to `CreateManyAsync` and use one name for each row, such as `row-7`.
`context.AsApplication(reason)` has the same overloads. A single row goes directly to its Dataverse entity set,
including the last row of a larger write when it is the only one left to send.

| Dataverse has a row with this ID | Result |
| --- | --- |
| No | The row is created |
| Yes, and this job created it | Its ID. Nothing is changed, also when the values differ now |
| Yes, anything else | `conflict`, which tells nothing about the row |

- Before it sends the row, the job claims the ID in PostgreSQL, and only while Dataverse has no such row. This claim and
  not the row itself proves where the row is from, so nobody can fake it with a column.
- A retry is the same job. A job that was submitted again is another one: it gets other step IDs, and the rows of the
  first job are a conflict for it.
- While a job is unfinished, no other job can create a row with an ID that it claimed. Afterwards the ID is free when
  there is no row.
- Claims are removed with their job. In an operation there is no claim, so every existing row is a conflict.
- Access is checked first. Someone who may not create the row does not learn whether the ID is taken.
- Each call asks Dataverse once for every 100 rows whether they exist. When Portaqor makes the ID, it does not ask.
- When Dataverse refuses the row, the claim is given back.
- Elastic tables have no transactions, so a bulk message can store some rows and still fail. Rows with chosen IDs go to such
  tables one by one in a batch. This is slower, and each row gets its own answer.
- One case stays open. An attempt can end without knowing whether its row arrived, because the worker or the answer was
  lost. If it did not arrive, and somebody else creates a row with the same ID before the next attempt, that attempt takes
  the row for its own. With `StepId` this cannot happen unless somebody copies the ID. Never take the ID from a page.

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
- `MaxRecordAge(time)` also limits grants used to announce file changes. The row and note checks for the file itself always run.
- `RequiresAlso(Privilege.Write)` limits all of them to people who [may also change the row](guides/permissions.md#read-only-for-people-who-may-write).
- `DiscardResult()` keeps the names of uploaded files [out of PostgreSQL](guides/personal-data.md#results-of-operations).
- Lists have 50 files a page, newest first. [Which notes are files](architecture.md#files).
- Only the uploader can replace or delete a file.
- Optionally add [`AnnounceChanges("case")`](guides/files.md#tell-other-pages) to send a `changed` event for
  the record after each successful upload, replacement or deletion. The scope must follow rows of this table
  on every site where the files are available.
- The extension must be accepted and, for common types, the first bytes must fit. Dataverse's limits also apply.
- An `IFileScanner` in the host's services scans every upload. A refused file is `wrong_type`.
- `ChecksFile<T>()` checks the uploads and replacements of [this registration only](guides/files.md#check-uploads).
- [Job](#jobs) files wait in PostgreSQL, or in your `ITemporaryFileStore`.

## Public operations

Use `Public` to let a signed-out visitor call an operation or start a job. The example requires a bot check
and lets the visitor read a case only when a number and postcode identify exactly one row.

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
| Bot check | Runs before the rule. `false` or an exception is `denied`. No answer in 5 seconds, a `TimeoutException`, or an outage of the service is `unavailable` without `Retry-After`: the code may be used up, so let the visitor solve a new one |
| Refusals | All are `denied`, after the same minimum time as every other failure |
| Proxy | `Portaqor:Proxy` must be set, or the service does not start |
| Without PostgreSQL | `unavailable` |
| Signed-in contacts | Same rule and bot check, with the limits for contacts |

## Jobs

A [job](guides/jobs.md) runs independently of the page. PostgreSQL stores the job and its completed steps.
Workers can repeat an interrupted step, so make each change safe to repeat.

### Import a file in batches

This example reads one name per line. It assumes `smp_externalid` is a unique key and that a conflict
means an earlier attempt already created that row. If other constraints can cause conflicts, verify
the existing row before counting a conflict as success.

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

### Register a job

Choose a target and rule as for [operations](#operations). Jobs support most operation options except
`ReadOnly`, `SharesRecordCheck` and `ExpectsVersion`. A job cannot return a file. The following options apply only to jobs.

| Method | Meaning |
| --- | --- |
| `StartableByPages()` | Pages can start it. Without this, only handlers and schedules can |
| `Resubmittable()` | Staff can [start a fresh job](guides/jobs.md#retry-or-submit-again) for the original contact. Cannot be combined with `Public` or `AcceptsFile` |
| `Watch(rule)`, `Cancel(rule)` | Who can see and who can cancel it. Default: `Rule.Owner()` |
| `LiveProgressData(maxBytes)` | Limit compact JSON data in live and replayed job events to 0–1024 bytes. Zero omits it and the default is 1024. The authorized status read keeps the full report |
| `ShownOn(scope, rule, includeStarter, listLimit)` | Override the initial list size (1–50, default 50) or hide the starter on a scope that allows contact IDs |
| `ShownOn(scope, rule)` | Show the unfinished jobs of a record to the [followers of its scope](guides/jobs.md#show-a-running-job-to-others) who pass this rule, without input or result. Once for each scope |
| `Input<T>(name, rule)` | An input that the job can wait for. Default rule: `Rule.Owner()` |
| `Attempts(count)` | Attempts before it fails. Default: 5 |
| `RetryDelays(delays, jitter)` | Pauses after ordinary failures, each from 100 ms to one day. The last repeats. Jitter ranges from zero to less than one and defaults to 0.2 |
| `OutageDelays(every, jitter)` | Backoff during outages, for the job and its end work. Default five seconds doubling to 45 seconds with up to 20% extra time |
| `TimeLimit(time)` | For each attempt. Default: one hour |
| `AtMost(count)` | How many can run at once for one site, over all instances |
| `OnEnded<THandler>()` or `OnEnded(handler)` | Code that runs [after every end](guides/jobs.md#clean-up-after-the-end) of the job, also when its worker is lost |
| `OnEnded<THandler>(outcomes)` or `OnEnded(outcomes, handler)` | Run the handler only for the selected `JobEnd` values |
| `NotifyStarter(delivery)` or `NotifyStarter(options)` | Tell the starting contact. Default `job.ended` to one active tab. [Choose outcomes, name, delivery and fields](guides/jobs.md#clean-up-after-the-end) with `JobNoticeOptions` |
| `EndAttempts(count)`, `EndLimits(timeLimit, runningPerSite)`, `EndRetryDelays(delays, jitter)` | Limits for the notice and hook together. Defaults are ten attempts, ten minutes each, general site limits and the usual retry delays |
| `DiscardData(after, afterFailure)` | Remove the input, result and messages [soon after the job ends](guides/personal-data.md#data-of-jobs): after 10 minutes, or a day if it failed. `KeepData()` is the exception when the host calls `p.DiscardResults()` |
| `OneAtATime(key)`, `OneAtATime(key, whenRunning)` | [One unfinished job for each key](#one-job-at-a-time) of its input, such as `input => input.OrderId` |
| `Exclusive(name, key, whenBusy)` | [Never at the same time](#work-that-must-not-overlap) as other jobs and operations with this name and key |
| `ReleaseLockWhileWaiting(inputs)` | Give up the key while waiting for the named inputs, or for all inputs when called without names. Reacquire it before resuming |
| `ReleaseLockBeforeEndHandler()` | Allow later work to run alongside `OnEnded`. By default cleanup keeps the key |
| `FromVersion(version, convert)` | Converts stored input of an older version. See [versions](#versions-of-a-job) |
| `SharedWith(sites)` | The same contact can follow, cancel and answer it on these sites too |

Handlers use `context.Jobs`: `StartAsync(name, input)`, `StartAsync(name, input, file)`,
`SendInputAsync(id, input, value)` and `CancelAsync(id)`. The rules of the job are checked for the originator of the
handler.

### One job at a time

`.OneAtATime(input => input.OrderId)` allows one queued, running or waiting job for each order on a site.
A unique index in PostgreSQL decides, so two starts at the same moment on two instances give one job.

| Another start with the same key | Default result (`WhenRunning.Reuse`) |
| --- | --- |
| By a page whose user passes the job's `Watch` rule | Status 200 with `{ "id": "…", "existing": true }`, the ID of the running job. The page can follow it |
| By any other page, also of another visitor | `conflict` without the ID |
| By `context.Jobs.StartAsync` | The ID of the running job when the originator passes `Watch`, else a `PortaqorException` with `Conflict` |
| By a schedule | The run is left out as `overlap`. **Run now** is a conflict |
| By staff with **Retry** or **Resubmit** | A conflict. The failed job stays as it is |

- The start rule comes first: a caller who may not start the job gets `denied` as before.
- When a start returns the existing job, **the new input and file are discarded**. No second job, file or audit
  entry is stored. The default compares only the key. Adding the selection to the key would allow different
  selections to run together.
- Use `.OneAtATime(input => input.OrderId, WhenRunning.RefuseDifferentInput)` to return `409 conflict` without
  the job ID when the job version, typed JSON input, stored file name or file content differs. Object member
  order does not matter. Array order does. The comparison uses the stored file size and SHA-256 digest.
  A missing file record also prevents reuse. A handler gets `ErrorCode.Conflict` under the same conditions.
- Use `WhenRunning.Refuse` to refuse all new starts on an occupied key, including identical input. This avoids
  revealing a match to callers who can watch the job. A retry of the original request key and content still gets
  its original answer. Schedules and staff actions keep the behavior above. Configure all instances alike.
- A job stays the only one until it has ended. When its worker is lost, that is after its next attempt or, without attempts
  left, when Portaqor marks it as failed. A new start then works. A job cannot start its own successor with the same key.
- The key is a text of at most 200 characters, compared exactly, or a GUID. A null or empty text does not limit that start.
  Portaqor stores only a hash. Jobs of other types and sites are separate. For one job on a whole site return a fixed text.
- An event with `Starts` ends with the running job when `Watch` accepts the caller, for example with `Rule.Systems()`.
  Otherwise the event is tried again later like any failed job.
- Inside an operation or step the job is stored with the result. If another start is faster in between, that commit fails with
  `conflict`. A step then runs again and finds the running job. An operation may have changed Dataverse by then,
  so prefer a start from the page or a step.

### Work that must not overlap

`OneAtATime` is about one type of job. When different jobs and operations change the same thing, give them one lock:

```csharp
p.Operation<OrderWork, None>("order.save").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline())
    .Exclusive("order", input => input.OrderId)
    .Handle((_, input, cancel) => WorkOnAsync(input, cancel));

p.Job<OrderWork, None>("order.finish").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline())
    .StartableByPages()
    .Exclusive("order", input => input.OrderId)
    .Handle((_, input, cancel) => WorkOnAsync(input, cancel));

p.Job<OrderWork, None>("order.print").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline())
    .StartableByPages()
    .Exclusive("order", input => input.OrderId, WhenBusy.Queue)
    .Handle((_, input, cancel) => WorkOnAsync(input, cancel));

static Task<None> WorkOnAsync(OrderWork input, CancellationToken cancel) => Task.FromResult(None.Value); // Your code.

public sealed record OrderWork(Guid OrderId);
```

PostgreSQL holds the lock, so it counts for all instances. `WhenBusy` says what happens to work that finds it taken:

| Work | `Refuse`, the default | `Queue` |
| --- | --- | --- |
| An operation | `conflict` with the reason `busy` | Waits for up to half of its time limit, then the same `conflict`. Its access is checked again after the wait |
| A job started by a page or a handler | `conflict` with the reason `busy`, and no job is stored | Is stored and stays `queued` until the lock is free |
| A job started by a schedule | The run is left out as `overlap`. **Run now** is a conflict | As above |
| **Retry** by staff | The job waits in the queue | The same |
| **Resubmit** by staff | A conflict | The new job waits in the queue |

**By default `Exclusive` holds the lock throughout `WaitForAsync` and `TryWaitForAsync`, even for days.**
To let another upload validate while a user chooses rows, call `.ReleaseLockWhileWaiting("selection")`.
Only an actual wait for that input releases the key. An answer already present at the wait keeps it.
The job waits in the queue until it can acquire the same key again, even with `Refuse`.
Recheck the record after the wait because another job may have changed it.

- With `Refuse` a job takes the lock when it is stored. A queued job takes it on its first claim. Delays, polls,
  retries and worker loss keep it. An operation holds it until it has answered.
- A matching `OnEnded` inherits the key in the transaction that finishes the job. Queued work and operations must wait
  or accept a `busy` conflict, including between cleanup attempts. Success, permanent failure, exhaustion of attempts or
  cancellation of the cleanup job releases the key. A failed cleanup may leave business changes for staff to resolve.
  A job cancelled without the key queues its cleanup behind the current holder. A notice alone needs no key.
- Choose `.ReleaseLockBeforeEndHandler()` only for handlers that can safely overlap other work.
  During a rolling upgrade the stricter registration wins. An older instance that announces end work without
  its lock policy can keep the key even for a notice. Older workers also keep keys during input waits.
  Complete the upgrade before relying on either opt-out. Cleanup already queued before the schema change keeps
  its old behavior.
- A job whose type [is switched off](guides/operations.md#switch-an-operation-or-job-off) holds no lock while it waits.
- When the process of an operation dies, its lock ends 15 seconds after its time limit.
- The key is a text of at most 200 characters or a GUID. A null or empty text needs no lock. Portaqor stores only a hash.
- The lock is for the whole environment, because all its sites change the same rows. For one lock on each site, put the site into the key.
- An operation that starts a job with the same name and key hands its lock over. A job that starts another one with its own
  key gets `busy`, or with `Queue` the new job runs after it.
- A repeated call with the same idempotency key gets its stored answer and never a conflict with itself.
- When a worker can run several jobs for the same key, it takes the earliest due job first, even across sites.
  A job whose site or contact has reached its limit waits for a slot. Other keys can run meanwhile.
- With `OneAtATime` as well, a start first looks for the running job. For separate uploads that must each run, use
  `Exclusive` with `WhenBusy.Queue` on its own and give each upload its own request key.
- Portaqor cannot protect what others change directly in Dataverse. Use [`ExpectsVersion`](#operations) for that.

### Steps, progress and results

- **A handler can run several times**, after an error, a restart or a wait. `StepAsync` returns the saved result of a
  finished step, so put every effect into a step.
- Use a unique name for each step in the job. Its JSON result can be up to 64 KB.
- Within a step, Portaqor saves queued jobs, live events, shared state changes and webhooks with the step
  result. Outside a step, these changes take effect immediately and can repeat on the next attempt.
  `State.TrySetAsync` and `State.UpdateAsync` always take effect immediately.
- `StartOnceAsync` starts work in a system without request keys [at most once](guides/jobs.md#work-with-systems-that-know-no-request-keys), and
  `PollAsync` asks until there is an answer or a deadline has passed. Both are steps, also in their names.
- An interrupted step runs again. Create rows with [an ID from `context.StepId`](#choose-the-id-of-a-new-row). Give
  `step.IdempotencyKey` to another system, or store it in a key column.
  The key includes the step name. To send it as an HTTP header, use step names made of ASCII letters,
  digits, hyphens and underscores. Recipients can trim trailing spaces or split values at commas.
- `ReportAsync` stores progress at most once a second: percent, a text, and up to 4 KB of data. Up to 1 KB of data
  reaches pages with the [live event](#live-updates). A page that gets `dataOmitted` instead reads the state of the job.
- `PartlySucceeded(failures)` ends the job as `partly_succeeded`.
- `context.File` is the job's file, deleted when the job ends. It is opened before every attempt, and a job whose file is gone fails.
- A job that has finished with its file can [release it](#release-the-file-of-a-job).
- `AllowStart(rule)` adds what must hold only when the job is started or submitted again. A job that
  [closes its own record](guides/jobs.md#a-job-that-closes-its-record) needs it.
- Access is checked before every attempt and every 30 seconds. A public job started by a contact or
  visitor checks its rule only at the start because a challenge answer may work just once.
  Incoming callers and schedules still undergo the regular checks for the same job.
  If a contact started it, the contact must remain active. If the job targets a row, the original row
  must still exist. A changed registration or input conversion cannot redirect the job to another row.

### Waiting for input

**A job with `Exclusive` keeps its key while waiting for input.** For long user decisions,
[release it for selected waits](#work-that-must-not-overlap) only when other work can safely proceed.

This example adds a `case.close` job. It assumes your table has an `smp_closereason` column.
The [sample job](guides/jobs.md) uses `case.checklist`.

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

Call `WaitForAsync` outside a step. If no answer is available, it ends the attempt and frees the worker.
When the answer arrives, the handler starts from the top. The wait returns the answer in `Value` and the
sender in `From`. Portaqor keeps early answers. Each wait consumes one answer, so a second wait for the
same name requires a second answer. If the deadline passes, the job fails with `input_deadline`.

To go on without an answer, use `TryWaitForAsync`. It returns null after the deadline.

Use `DelayAsync` for a longer scheduled pause, **outside `StepAsync` only**. Each pause ends the attempt,
frees the worker and adds timeline rows for the delay and the next attempt. The handler restarts from the top.
Put earlier work in steps so it can reuse the results. Let `Portaqor.Traverse.JobSuspendedException` pass through
any catch block. The engine ignores the handler result after suspension. Allow about 5 seconds as a practical
minimum for planning.
The queue is normally checked every second, so a shorter delay can resume sooner. A busy worker pool can take longer.

Use `PollAsync` for status in another system. It records the answer under one step name, can make short probes
in the same attempt and releases the worker for long pauses. Call it outside a step too.

```csharp
p.Message<ApprovalNeeded>("case.approval-needed");
p.Job<RemindManager, None>("case.remind-manager")
    .OnRecord("smp_case", input => input.CaseId, Privilege.Read)
    .Allow(Rule.Baseline())
    .Input<Approval>("approval", Rule.All(Rule.Roles("Case manager"), Rule.Baseline()))
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
    {
        for (var day = 1; day <= 3; day++)
        {
            await context.StepAsync($"remind {day}", (_, stop) => context.Live.SendAsync(
                new LiveAudience(roles: ["Case manager"]), new ApprovalNeeded(input.CaseId), stop), cancel);
            if (await context.TryWaitForAsync<Approval>("approval", TimeSpan.FromDays(1), cancel) is not null) return None.Value;
        }

        throw new PermanentJobException("No manager has answered.");
    });

// Asks another system every 10 minutes whether a report is ready, for a day at most.
p.Job<None, None>("report.collect")
    .WithoutRecord("One report for the whole site.")
    .Allow(Rule.Systems())
    .Handle(async (context, _, cancel) =>
    {
        var ready = await context.PollAsync<bool>("ready", stop => IsReadyAsync(context, stop),
            Backoff.Every(TimeSpan.FromMinutes(10)), TimeSpan.FromDays(1), cancel);
        if (ready is true) return None.Value;
        throw new PermanentJobException("The report did not become ready.");
    });

static async Task<bool?> IsReadyAsync(JobContext context, CancellationToken cancel)
{
    using var answer = await context.Service("reports").GetAsync(new Uri("daily", UriKind.Relative), cancel);
    return answer.IsSuccessStatusCode ? true : null;
}

public sealed record RemindManager(Guid CaseId);
public sealed record ApprovalNeeded(Guid CaseId);
```

| | `WaitForAsync` | `TryWaitForAsync` | `DelayAsync` |
| --- | --- | --- | --- |
| State meanwhile | `waiting` | `waiting` | `queued` |
| An answer in time | Continues at once | Continues at once | Is kept for a later wait |
| When the time is over | `failed` | Continues, and returns null in this and every later attempt | Continues |
| An answer after the deadline | `conflict` | Is kept for the next wait for this name | |

- A waiting or delayed job uses no worker and does not count as running. It still counts as an unfinished job of its contact.
- The time runs from the first attempt that comes to the wait. Restarts and failed attempts do not extend it. The job can
  continue some seconds later, or when a worker is free. Cancelling ends it at once.
- Waits for the same name, and delays, are told apart by their order. Call them in the same order in every attempt,
  and decide with values from steps. A job that skips a finished phase would otherwise give the next wait the old answer.
- If the order can change, give each wait a key: `WaitForAsync<Approval>("approval", deadline, key: "phase-2", cancel)`.
  `TryWaitForAsync` and `DelayAsync` take one too. A key returns the same answer in every attempt, whatever came before it.
  Use another key for each wait, with a number in a loop.
- Each round runs the handler from the top and adds to the timeline. For something that repeats all the time use a [schedule](#schedules).
- A job with a file cannot wait longer than the file is kept, [24 hours](#workers-live-updates-and-files) after the upload by default.
  All waits together count. A job that is still waiting then ends as failed, also with `TryWaitForAsync` and `DelayAsync`.
  A job that has [released its file](#release-the-file-of-a-job) can wait as long as any other.

### When it is too late to cancel

Call `DisallowCancelAsync` directly before work that cannot be undone:

```csharp
p.Job<OrderWork, None>("order.deliver").OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Baseline())
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
    {
        await context.StepAsync("prepare", (_, stop) => WorkOnAsync(input, stop), cancel);
        await context.DisallowCancelAsync(cancel);
        await context.StepAsync("deliver", (_, stop) => WorkOnAsync(input, stop), cancel);
        return None.Value;
    });

static Task<None> WorkOnAsync(OrderWork input, CancellationToken cancel) => Task.FromResult(None.Value); // Your code.
```

- From then on pages get `can.cancel: false`, and a cancellation by a page, a handler or staff is a `conflict` with the reason `too_late`.
- The job goes on to its own end, also after a shutdown, a lost worker, a failed attempt or a retry by staff.
- It counts at once, also inside a step. When somebody has cancelled before, it throws an `OperationCanceledException` and the job ends
  as `cancelled` before the work.
- The erasure of a contact waits five minutes for such a job and then cancels it. `work discard` after a restore also ends it.

### Release the file of a job

Call `ReleaseFileAsync` at the end of the step that uses the file. Portaqor then deletes the content, and the job goes on
without it: it can wait for days, and a later attempt also works after a failover that lost the file.

```csharp
p.Job<ScanInput, None>("scan.approve")
    .WithoutRecord("The scan goes to the archive.")
    .Allow(Rule.Roles("Case manager"))
    .AcceptsFile(20, ".pdf")
    .Input<Approval>("approval", Rule.Roles("Case manager"))
    .StartableByPages()
    .Handle(async (context, input, cancel) =>
    {
        await context.StepAsync("copy", async (_, stop) =>
        {
            await using var content = await context.File.OpenReadAsync(stop);
            using var answer = await context.Service("archive").PutAsync(
                new Uri($"scans/{context.JobId}", UriKind.Relative), new StreamContent(content), stop);
            answer.EnsureSuccessStatusCode();
            await context.ReleaseFileAsync(stop);
        }, cancel);
        await context.WaitForAsync<Approval>("approval", TimeSpan.FromDays(3), cancel);
        return None.Value;
    });

public sealed record ScanInput([StringLength(200)] string Title);
```

- In a step the release is stored with the result. A step that is interrupted before that still has its file.
  Outside a step it counts at once.
- Afterwards `context.File` throws. Read it only in the step, and return from the step what later code needs, such as the name.
- Releasing again does nothing. Staff can [retry](guides/operations.md#intervene-in-a-job) a failed job that has released its file.

### How an attempt ends

| The handler | The job |
| --- | --- |
| Returns | `succeeded` or `partly_succeeded` |
| Throws `PermanentJobException` | `failed` at once. The page sees the message, `Reason` and `Details` |
| Cannot confirm the work of `StartOnceAsync` | The [confirmation window](guides/jobs.md#work-with-systems-that-know-no-request-keys) starts with the first probe and persists across retries. If no probe finds the work, `PermanentJobException.Code` is `outcome_unknown` and an uncaught exception ends the job |
| Throws `PortaqorException` with `Invalid` or `Denied` | `failed` or `denied` at once. The page sees the messages of `InvalidField` and `InvalidFields` |
| Loses a dependency or throws `PortaqorException` with `Unavailable`, or stops during shutdown | Queued again. This does not count as an attempt. After an outage it waits as long as the other side asks, or else 5 seconds that double up to 45 seconds by default |
| Throws anything else, or reaches the time limit | Runs again after 10 seconds, 30 seconds, 2 minutes and 10 minutes by default, then `failed` |

Set `RetryAfter` when the handler knows when another attempt makes sense:

```csharp
p.Job<None, None>("archive.close-month")
    .WithoutRecord("One archive for the whole site.")
    .Allow(Rule.Systems())
    .Handle(async (context, _, cancel) =>
    {
        using var answer = await context.Service("archive").GetAsync(new Uri("state", UriKind.Relative), cancel);
        if (await answer.Content.ReadAsStringAsync(cancel) == "closing")
            throw new PortaqorException(ErrorCode.Unavailable, "The archive is closing.") { RetryAfter = TimeSpan.FromMinutes(2) };
        return None.Value;
    });
```

The job does not run before that time. By default it can start up to a fifth later, so that many jobs do not come back at once. Set the extra fraction with the jitter of `OutageDelays` for `Unavailable` and of `RetryDelays` or `EndRetryDelays` for failures.
`RetryAfter` works for `Unavailable` and for every code that counts as a failure, such as `Conflict`. It does not change
the number of attempts. More than one day counts as one day, and zero or less as not set. In an operation the page
gets it as `Retry-After`, but with `Unavailable` only when nothing can have happened yet.

### Versions of a job

Raise `version` when stored input no longer fits the type, and give a `FromVersion` for each older version. Give a step
a new name when its result changes.

### Job states

| State | Next |
| --- | --- |
| `queued` | `running`, `cancelled` |
| `running` | `waiting`, `queued` for another attempt or after `DelayAsync`, or a final state |
| `waiting` for input | `queued` when the input arrives, `failed` or with `TryWaitForAsync` `queued` after the deadline, or `cancelled` |
| `succeeded`, `partly_succeeded`, `failed`, `cancelled`, `denied` | Final. Staff can retry a `failed` job unless they have already submitted a replacement or its data is [discarded](guides/personal-data.md#data-of-jobs) |

Cancellation prevents another attempt. A running handler can still finish after a cancellation request, and can
[close the job for cancellations](#when-it-is-too-late-to-cancel).
Here is the state of an import with one rejected row. Empty members are omitted.

```json
{
  "id": "0197a3c2-5b1e-7c44-9d3a-2f6b8e0c1a57",
  "type": "case.import",
  "record": { "table": "smp_case", "id": "0197a3c2-77d0-7e02-b1c4-90e5d2a8f613" },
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
| `record` | Table and ID of the row that the job is about. Missing in a job without one |
| `version` | Increases on each state change. This is separate from the registered input version |
| `percent`, `step`, `data` | The last progress. A [live event](#live-updates) carries `data` up to 1 KB |
| `result`, `failures` | After success |
| `waitingFor`, `deadline` | Name of the input, and until when, in state `waiting` |
| `code` | Reason the job did not succeed. Possible values include an [error code](#errors), `time_limit`, `worker_lost`, `input_deadline` or `discarded_after_restore` |
| `message` | The text of `PermanentJobException` |
| `fields` | The messages of `InvalidField` or `InvalidFields` by field, with the code `invalid` |
| `reason`, `details` | What the handler named with `Reason` and `Details` of its exception. `detailsOmitted` is `true` when the details were larger than 4 KB. The reason is `file_gone` when the uploaded file of the job was lost |
| `can` | `{ "cancel": true }` when the caller may cancel the job now. `false` without the right, after a cancellation, when it is too late, and after the end. Missing when Dataverse cannot be asked |
| `discarded` | `true` when the data of the ended job was [removed](guides/personal-data.md#data-of-jobs). Then `step`, `data`, `result`, `failures`, `message`, `fields`, `reason` and `details` are missing |

### Schedules

Use `p.Schedule` to queue a registered job on a five-field cron schedule. This example runs at 03:00
in Berlin and removes drafts older than 90 days. It uses the jobs application user's permissions across
all drafts. Choose a deletion policy appropriate for your application.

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
  With [`OneAtATime`](#one-job-at-a-time) so does any other unfinished job with the same key.
- With several environments, use `OnSites` with sites of one environment. The job runs once for the group and belongs to its first site.
- PostgreSQL checks the time after locking the schedule. A run that is already too late at that point
  counts as missed even if a worker noticed it earlier.

`context.Schedule` is a `ScheduleRun` for jobs started directly by a schedule. It can be null for older stored
jobs and is null for other jobs, including child jobs. Each retry sees the [same values](guides/jobs.md#schedule-a-job).

| Member | Meaning |
| --- | --- |
| `DueAt` | Scheduled instant in UTC, or null for **Run now** |
| `Skipped` | Earlier occurrences skipped when queuing this run |
| `IsManual` | True when staff chose **Run now** |

## Live updates

A scope identifies what a page can follow. A key selects one item in that scope. For example, a page
can follow the `order` scope with an order ID. The server checks each subscriber's access.

Use `ChangedAsync` to tell pages to reread a record, a message to send a small payload or shared state
for temporary values such as the name of a field someone is editing. See the
[browser callbacks](../src/client/README.md#live-updates), [stream format](#live-stream) and [SignalR transport](guides/signalr.md).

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
| `Message<T>(name, scopes)` | A message for these scopes. Omit scopes to address signed-in contacts or web roles across the site. Register each name once. Several names can use the same type |
| `WithoutReplay()` | Deliver the preceding message or broadcast to [live streams only](guides/live-updates.md#choose-who-can-receive-a-message-later). Requires `AllTabs` |
| `NamedRecipientsOnly()` | Allow the preceding message only to explicit contacts or the sender's own pages. Works for either delivery mode |
| `KeptFor(lifetime)` | After `Message` or `Broadcast`, set a [shorter retention](guides/live-updates.md#send-and-withdraw-a-named-message) for this name |
| `Message<T>(name, LiveDelivery.OneActiveTab, scopes)` | A retained notification for one active tab per contact on each site. Omit scopes for a site-wide audience or a direct recipient |
| `RequiresAlso(privileges)` | A follower also needs these rights on the row, for example Write in a scope for editors |
| `MaxDecisionAge(time)` | Age of facts for a scope check, zero to one hour. Zero always asks. Streams default to `Decisions:MaxAge` capped at 30 seconds. An explicit `Live:MaxDecisionAge` replaces that cap and also limits this setting. Handlers use the shorter of their own age and the scope's explicit age |
| `MaxRecordAge(time)` | Caps the age of a successful record check for this scope. Zero disables reuse. The host and handler limits still apply |
| `RecheckEvery(time)` | How often to run this scope's rule on an open stream, one second to one hour. The default is about 30 seconds. Longer intervals [delay revocation](guides/live-updates.md#choose-how-often-to-check-a-scope) |
| `TrackPresence(includeContactIds: false, announceChanges: false)` | Opt a scope into distinct contact counts and discovery. Set the first flag only if handlers need to list identities. Set the second to [tell pages](guides/presence.md#keep-the-count-current) when a contact comes or leaves |
| `Conversations<T>(keep, idle)`, optionally with [options or a selector](#conversation-requests) | [Temporary conversations](guides/presence.md#talk-on-a-record) among signed-in viewers. Enables presence with a five-second leave delay by default. Keeps 1 to 100 messages of at most 4 KiB each, for one second to 24 hours after the last send |
| `Details<T>()` | With `TrackPresence(includeContactIds: true)`: pages may [say more about their contact](guides/presence.md#show-who-does-what), at most 1 KB, checked like an input. Announces changes by default |
| `Details<T>(announceChanges, maxBytes)` | Silence detail changes or lower their limit to 1–1,024 bytes. Join and leave announcements can stay on independently |
| `ViewerRoles(names)`, `ViewerRoles(maxAge, names)` | Opt into [verified web roles](guides/presence.md#show-a-verified-role-label) for a scope with `Details<T>()`. Choose 1 to 64 exact names. The optional age from zero to one hour can only shorten the scope and caller decision ages |
| `PollPresenceFor(foreground, hidden)` | [Limit poll leases](guides/presence.md#when-counts-change) to 1–15 and 1–90 seconds respectively. Zero disables renewal by that kind of poll |
| `LeaveAfter(time)` | How long a contact still counts after the last stream closed. Zero or 1 to 30 seconds, up to 5 minutes with [conversations](guides/presence.md#return-after-navigation). Default 1.2 seconds when announcing changes, 5 with `Details`, `Conversations` or `EndsWithPresence` |
| `Broadcast<T>(name)` | A separate public message type for all authorized streams of a site, including visitor job streams |
| `Broadcast<T>(name, includeVisitors: false)` | Broadcast to signed-in contacts only |
| `Broadcast<T>(name, LiveDelivery.OneActiveTab)` | A retained notification available to each signed-in contact on a site |
| `State<T>(name, scope, expiresAfter, durable)` | Shared values that end after 1 second to 1 day. Omit both options for one day. Defaults to durable [storage](guides/personal-data.md#shared-state-and-backups) |
| `State<T>(name, scope, options)` | [StateOptions](guides/live-updates.md#choose-state-defaults) selects storage, lifetime, audience rules, hints and limits for one registration |
| `State<T>(name, scope).EndsWithPresence()` | Also ends when the author or an addressed contact leaves the key. Requires site-local presence |
| `ServerState<T>(name, expiresAfter, durable)` | Site-local state without a scope or events. Also accepts `StateOptions`. Leave `EndsWithPresence`, `AnnounceChanges` and `ExportValueType` off or unset. Your handler must authorize access |

| In a handler | Effect with the default `LiveDelivery.AllTabs` |
| --- | --- |
| `Live.ChangedAsync(scope, key)` | Tells pages to read the row again. Usual after every save |
| `Live.SendAsync(scope, key, message)` | Sends a message to the pages that follow the scope |
| `Live.SendAsync(name, scope, key, message)` | Selects a registration by name and returns the message ID. Every message and broadcast method also accepts a name first |
| `Live.WithdrawAsync(messageId)` | Removes a named send by the same sender on the same originating site from replay and pending notifications |
| `Live.SendToOthersAsync(scope, key, message)` | As `SendAsync`, excluding every tab of the sending contact. Requires a contact |
| `Live.SendToSelfAsync(scope, key, message)` | As `SendAsync`, limited to the sending contact's tabs that follow this key. Requires a contact |
| `Live.BroadcastAsync(message)` | Sends a registered broadcast to all current streams of the sites of this call. Visitors cannot send |
| `Live.SendToContactAsync(contactId, message)` | Sends a message to all open pages of one contact |
| `Live.SendAsync(audience, message)` | Sends to signed-in contacts who match any contact ID or web role in a `LiveAudience` |
| `Live.SendAsync(scope, key, audience, message)` | Restricts the audience to authorized subscribers of this key on the sending sites |
| `Live.Presence.CountAsync(scope, key)` | Counts distinct contacts following this key on the current site |
| `Live.Presence.ActiveAsync(scope, page)` | Lists active keys visible to the caller with a contact count for each |
| `Live.Presence.ViewersAsync(scope, key, page)` | Lists contact IDs for an authorized key when identity tracking is explicitly enabled |
| `Live.Presence.ViewersAsync<T>(scope, key, page)` | The same as `PresentContact<T>` with `ContactId`, `Since` and the `Details` of its page, in a scope with `Details<T>()`. `Roles` is server-only and empty unless the scope selects names |
| `Live.Presence.AudienceAsync(scope, key, references)` | Resolves the `Ref` of each current viewer to a `LiveAudience` for use in a handler |
| `State.SetAsync(name, key, entry, value, options)` | `StateWriteOptions` sets a shorter lifetime and an optional audience for this write |
| `State.SetAsync(name, key, entry, value, audience)` | Limits reads and hints to [selected recipients](guides/live-updates.md#share-a-value-with-selected-viewers) |
| `State.GetAsync`, `SetAsync`, `RemoveAsync` | Reads, sets or removes an entry. Pages get `state` and read it with an operation |
| `State.ClearAsync` | Removes every entry of a key at once and sends one `state` event per distinct audience. An empty state sends none |
| `State.TrySetAsync` | Sets an entry unless somebody else holds it. It informs people and does not protect data |
| `State.AppendAsync(name, key, value, keep)` | Adds a value to a list and removes the oldest beyond `keep`, up to 100. See [a list of the last changes](guides/live-updates.md#show-the-last-changes) |
| `State.UpdateAsync(name, key, entry, old => next)` | Changes an entry from its current value, so that no change of others is lost. Return null to remove it |

A handler that runs for a contact reaches only keys that the scope's rule allows them. A message or value has at most
64 KB. Give a `LiveAudience` up to 64 exact role names and up to 256 contact IDs. Supply at least one recipient.
With `AllTabs` the union selects a stream once even when both the contact and several roles match. Separate tabs each receive
the notice. A replay or a second call can deliver it again. See [targeting](guides/live-updates.md),
[active forms](guides/presence.md) and [browser integration](guides/browser-integration.md).

With [`OneActiveTab`](guides/live-updates.md#notify-one-active-tab), use the same send methods.
Portaqor stores the message for the destination site and sends an empty hint over the stream.
Each eligible signed-in contact can [claim the notification](#claim-and-acknowledge-notifications) from
one tab at a time. Membership of several selected roles gives the contact one claim. Separate sends
create separate notifications. Row changes, shared state and job progress keep their normal behavior.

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

An external system posts to `/v1/hooks/{caller}/{event}`. A credential authorizes all events registered
for that caller. Use a separate caller and credential for each system. Reusing an API key, signing
secret or OAuth client with the same issuer and audience grants access to both sets of events.
See [integration examples](guides/integrations.md)
and [caller settings](#callers).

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
- **Event ID.** Select it with `EventId` or `EventIdHeader`. Portaqor recognizes a repeated ID for
  [30 days by default](#database-limits-and-retention). Standard Webhooks, Dataverse webhooks and
  [plug-in events](#dataverse-plug-in-events) supply their own IDs. Choose a non-secret identifier.
  Portaqor stores it with the job and rejects
  `Authorization`, `Proxy-Authorization`, `Cookie` and the caller's API key header as `EventIdHeader`.
- **With `HmacSha256`, an ID header counts only when `SignedPrefix` holds its value.** Otherwise the signed content is the
  ID, and a sender that signs each retry anew starts the handler again.
- A signed message counts once for a caller, even when sent to two events.
- Signatures with a time are refused when the clocks differ by more than five minutes. A caller can set a shorter `SignatureWindow`.
- To accept a smaller body on one event add `.MaxBodyKb(64)`, with a value from 1 to 102400 KB. The host enforces the caller's
  `BodyKb` as it reads. Only after verifying the caller does it check the event's limit, before parsing or storing the event.
- Add `.FailureDisclosure(FailureDisclosure.CodeOnly)` to an event to withhold validation fields and handler failure information.
  `ReasonOnly` allows a machine-readable reason. The default `Full` includes the usual validation fields.
  The event worker applies this choice to new failure entries. A job started by the event has its own policy.
- End an event registration with `Handle` for custom work or `Starts("order.review")` to queue a named job
  with the event as input. Use `Starts("review", change => new Review(change.Row.Id))` to map the input.
  Keep the mapping free of side effects. Portaqor checks the destination, input type, caller sites and
  start rule at startup. The job must accept input without a file. The worker validates the mapped
  value and evaluates the full job rule, including custom checks, for the original caller.
- `Starts` saves the child job and the event's `queue` step together. The two jobs share a reference.
  A `202` confirms receipt before either job runs. See the [order notification example](guides/integrations.md#order-changes).
- A queued event remembers its `Starts` destination. If you change the job name or switch between
  `Handle` and `Starts`, a worker with the changed registration denies pending events. Drain the queue
  before changing a registration, or use a new event name and keep the old registration until it finishes.
- `DataverseTableEvent("order.changed", "smp_order")` accepts row webhooks for one table. Use
  `DataverseEvent("order.changed")` to receive changes across tables. `DataverseChange` holds column names. Read the row to get current values.
- `DataverseAction<T>("review", "smp_RequestReview")` receives an [unbound action](guides/integrations.md#custom-apis-and-plug-ins).
  Only keys matching JSON property names of `T` in `InputParameters` are projected. The event ID combines the
  organization, operation (or request), step and exact message name. A new execution has its own ID.
- All three native Dataverse webhook registrations require an API key and check the organization against the caller's environment.
  Direct changes by the application users are ignored unless `ignoreOwnChanges: false`. With `ActAs: PortalUser`
  some can still arrive.

| Status | Meaning for the caller |
| --- | --- |
| 202 | Stored now or before, or ignored as a direct change by the application user |
| 400 | The body does not fit, the event ID is missing, or the address has a query |
| 401 | Wrong credential, or unknown caller or event |
| 403 | A Dataverse webhook or plug-in event from another organization |
| 413, 415 | Body too large, or sent with a `Content-Encoding`. The content type is not checked |
| 503 | Too many calls, too many bodies in memory, or no database. Send it again after `Retry-After` |

### Dataverse plug-in events

`CallerBuilder.DataversePlugin<T>(name)` accepts a JSON object from a trusted plug-in. Use
`CallerSignIn.ApiKey(header)` or `CallerSignIn.OAuth()` with a dedicated application identity.
End the registration with `Handle` or `Starts`, as for [other events](#incoming-calls).

`T` must be a reference type implementing `IDataversePluginEvent` with three nonempty `Guid` properties.

| Property | Source |
| --- | --- |
| `OrganizationId` | Dataverse execution context. Must match the caller's environment |
| `InitiatingUserId` | The Dataverse system user who started the operation, from the execution context |
| `RequestId` | A distinct ID for each request, kept across retries |

Declare any additional fields on `T`. Portaqor derives the event ID from the three GUIDs and rechecks
the ID and organization when the event runs. Omit `EventId` and `EventIdHeader`. For the same environment,
caller and event, changing only a business field such as the order ID still counts as a duplicate.

The registered system remains the originator. Anyone with its credential can assert a user ID.
`Rule.Callers` checks the system only. [Authorize the user and row](guides/power-platform.md#adapt-the-job)
in your application. Portaqor never treats the initiating user as a portal contact.

### Catch-up

A catch-up uses Dataverse change tracking to [recover missed changes](guides/integrations.md#catch-up).
Enabling change tracking on the table is permanent. Register the columns to read, a five-field cron
expression and a handler. `Every` defaults to UTC and accepts an IANA time zone as its second argument.
With several environments, use `OnSites` to select sites in one environment.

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

The handler receives a `ChangeSet` for each page. A normal incremental run with no changes can finish
without calling it. An empty table still produces a final page during a full read.

| Member | Incremental read | Full read |
| --- | --- | --- |
| `FullRead` | `false` | `true` on every page, even when resuming |
| `Changed` | Created and updated rows together | All current rows, one page at a time |
| `Deleted` | IDs of deleted rows | Empty. Compare against the complete set of current rows to find deletions |
| `IsLast` | True on the last page | True on the last page |

The first run reads the whole table. Portaqor starts another full read if the saved position expires or
the Dataverse organization changes. It saves the position after the handler returns, so an interrupted
page can arrive again. Step names apply to one page. [Version 2 jobs](guides/upgrade.md) keep the saved
steps for full and incremental reads separate.

### Outgoing calls

Use `p.Service` to register an HTTP API. Set its [base address and credentials](#services) on the server.
An [operation](guides/integrations.md#call-an-external-api-from-power-pages) can call it directly and return
a typed result to a Power Pages page. Use [`WithoutRecord`](guides/implicit-grant.md#call-an-external-service)
when the decision needs no business row. Choose a rule for the caller in either case.

This job sends the order in a saved step. The receiving service needs to recognize the same `Idempotency-Key` on a retry.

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
            using var answer = (await context.Service("erp").SendAsync(request, stop)).EnsureAccepted("Send order");
            await context.Webhooks.SendAsync(new OrderSent(input.OrderId), stop);
        }, cancel);
        return None.Value;
    });

public sealed record SendOrder(Guid OrderId);
public sealed record OrderNumber(string Smp_Number);
```

- Sign-ins: `ApiKey(header)`, `ClientCredentials()`, `ManagedIdentity()`, `Handler<T>()` with your `DelegatingHandler`,
  or `None()`. With `FromSettings()` the setting `SignIn` [chooses one of them](#services), for example a key in test and
  a managed identity in production. Addresses and secrets are always settings.
  To restrict this choice to approved sign-ins, use `ServiceSignIn.FromSettings(ConfiguredSignIn.ManagedIdentity, ConfiguredSignIn.ClientCredentials)`.
  In this example the host refuses to start if a setting selects `ApiKey` or `None`.
- A service that needs other limits than the default can say so in code:
  `p.Service("erp", signIn, new ServiceLimits { Timeout = TimeSpan.FromMinutes(2), MaxResponseMb = 50 })`. [Settings](#services) still win.
- Use relative addresses under the configured base URL. Keep destinations, methods and authentication
  headers in server code. Portaqor checks the destination and does not follow redirects.
- Reuse the client provided by `context.Service(name)`. Do not dispose it.
- Portaqor can retry GET, HEAD, [marked questions](#questions-by-post) and calls with one nonblank `Idempotency-Key` up to twice after a lost connection,
  a timeout, 408, 429 or 5xx. It needs a body it can send again. Streams are sent once.
  Set `MaxRetries` to change the two retries. To suppress both transport retries and the separate retry on a refused token,
  set `MaxRetries` to 0 and `RefreshOnUnauthorized` to false. Job attempts have a separate budget.
  Use a key without commas. Portaqor treats a comma as a separator between values and sends the write once.
- For a service that starts work on GET, [mark the request](#changes-by-get). It is then sent once.
- A custom sign-in handler must preserve the method and idempotency key, even for streams.
  On a retry, keep the same resource and body.
  Portaqor checks the path of keyed writes and whether it can send the body again. It refuses to send a read
  to a path marked with `Changes`. Keep the data and the meaning of any query parameters the same.
  A POST question registered with a query must keep that exact query.
- A service that stays unreachable gives `unavailable`, and a job tries again later.
- With `LogCalls` (the default), each call writes one line to the log with the service, method, status and time, for all its attempts together. The address is not
  in it, because a path can hold names, IDs and keys as well as a query can.
- In a `ReadOnly` operation the handler can only use GET, HEAD and marked questions. Anything else, also a [marked GET](#changes-by-get), fails before it is sent.

#### Refusals of a service

`EnsureAccepted` returns an answer with a status of 2xx. Any other answer ends the work in the way that its status asks for:

```csharp
p.Job<ShipmentRequest, None>("shipment.send")
    .OnRecord("smp_order", input => input.OrderId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Handle(async (context, input, cancel) =>
    {
        using var answer = (await context.Service("erp").PostAsJsonAsync("shipments", input, cancel)).EnsureAccepted("Ship order");
        return None.Value;
    });

public sealed record ShipmentRequest(Guid OrderId);
```

| Status | A job | An operation |
| --- | --- | --- |
| 408, 429, 502, 503, 504 | Waits and runs again, as long as the service asks with `Retry-After`. It does not count as an attempt | `unavailable` |
| 500 and 505 or higher | Counts as an attempt and runs again until the job runs out of attempts | `failed` |
| 400, 401, 403, 404, 409, 413, 422, 425 and the other 4xx, and 501 | `failed` at once, because the same request gets the same answer | `failed` |
| 3xx | `failed` at once. Portaqor never follows a redirect, so correct the address in the settings or in code | `failed` |

- To change the classification for one action use, for example,
  `answer.EnsureAccepted("Ship order", status => status == HttpStatusCode.Conflict ? ServiceFailure.Temporary : ServiceFailure.Default)`.
  The callback receives only the unsuccessful status. `Temporary` waits, `Counted` uses an attempt and `Permanent` ends the job.
  Portaqor handles 429, 502, 503 and 504 in the transport before this callback.
- The only text is `Ship order: the service answered 400.` The body, the address and the headers of the answer are never
  stored, logged or shown, because a service can repeat your data or credentials in them. Read the body before the
  call when the page needs something from it. Put no personal data into the name of the action.
- On a 401 with `RefreshOnUnauthorized` enabled, the built-in token provider first requests a fresh token and tries once more if the body can be sent again.
  A 401 that reaches `EnsureAccepted` ends the job.
- When a 409 or a 404 means that the work is already done, look at `StatusCode` before you call it.
- The refused answer is disposed, so its place is free for the next call.

#### Questions by POST

Some services take a question in the body of a POST, for example a list of IDs. Name such a path when you
register the service. An operation with `ReadOnly()` can then ask it, and Portaqor stores no result.

```csharp
p.Service("contracts").Asks("versions");

p.Operation<ContractIds, ContractVersions>("contract.versions")
    .WithoutRecord("Version numbers are public to every signed-in contact.")
    .Allow(Rule.SignedIn())
    .ReadOnly()
    .Handle(async (context, input, cancel) =>
    {
        using var answer = await context.Service("contracts").PostAsJsonAsync("versions", input.Ids, cancel);
        answer.EnsureSuccessStatusCode();
        return new ContractVersions((await answer.Content.ReadFromJsonAsync<string[]>(cancel))!);
    });

public sealed record ContractIds([MaxLength(100)] string[] Ids);
public sealed record ContractVersions(string[] Versions);
```

- A marked POST is treated like GET everywhere. Portaqor can retry it, and it does not count as a change when an
  operation that writes fails later. Only name a path that changes nothing. Do not mark one that accepts a value
  only once, such as a CAPTCHA check.
- The path is relative to the configured base URL and must match the request exactly, with the same case, slashes and
  query string. A request to `versions/`, `Versions` or `versions?all=1` is not the question above. There are no patterns.
- Only POST can be marked. A custom sign-in handler can change the query string of a question but not its path.
- Startup fails when a path is malformed or its service is not registered.

#### Changes by GET

Some old services start work when they get a GET, for example `GET start-copy?id=…`. Portaqor would repeat it after a
500, a timeout or a lost connection, and the service would start the work again. Name such paths when you register the
service, or mark one request:

```csharp
p.Service("contracts").Changes("start-copy");

p.Operation<CopyContract, None>("contract.copy")
    .OnRecord("smp_contract", input => input.ContractId, Privilege.Write)
    .Allow(Rule.Baseline())
    .Handle(async (context, input, cancel) =>
    {
        using var copy = await context.Service("contracts").GetAsync($"start-copy?id={input.ContractId}", cancel);
        copy.EnsureSuccessStatusCode();

        // Or for one request, whatever its path is.
        using var request = new HttpRequestMessage(HttpMethod.Get, $"notify?id={input.ContractId}").HasEffect();
        using var notified = await context.Service("contracts").SendAsync(request, cancel);
        return None.Value;
    });

public sealed record CopyContract(Guid ContractId);
```

- A marked request is treated like a POST. It is sent once unless it has an `Idempotency-Key`, and a read-only operation
  cannot send it. When it may have arrived and the operation then fails, a repeated call gets `outcome_unknown`
  and does not run the handler again.
- In a job, put it into a step of its own. If the worker is lost before the step is saved, the step runs again.
- `Changes` takes paths without a query string. A path counts with every query string, in any case and with or without a
  slash at the end. A path cannot be in both `Asks` and `Changes`.
- Portaqor sends a request that must not be repeated with `Content-Length: 0` when it has no body. Otherwise .NET could
  send it again on a new connection.

### Outgoing webhooks

```csharp
p.Webhook<OrderSent>("order.sent");

public sealed record OrderSent(Guid OrderId);
```

`context.Webhooks.SendAsync(payload)` sends to every endpoint in the [settings](#webhook-endpoints) that lists this
type. The body is `{ "type", "timestamp", "data" }` with at most 1 MB, signed in the format of Standard Webhooks. A
status of 2xx counts as received. By default there are up to 10 attempts over about three days. An endpoint that fails 20
times in a row over at least an hour is paused until staff resume it. Adjust those thresholds and the delay per
[webhook endpoint](#webhook-endpoints).

## Configuration

Portaqor reads .NET configuration from the `Portaqor` section. Set the PostgreSQL connection separately
under `ConnectionStrings:Portaqor`. Use [`check`](#commands-and-health) to validate settings before serving requests.

| Configure | Settings |
| --- | --- |
| One or more portals | [Environments and sites](#environments-and-sites), [access paths](#access-paths), [staff page](#staff-page) |
| Storage and capacity | [Database, limits and retention](#database-limits-and-retention), [workers, streams and files](#workers-live-updates-and-files) |
| Public access | [Proxy](#proxy) |
| External systems | [Services](#services) for outgoing requests, [callers](#callers) for incoming events, [webhook endpoints](#webhook-endpoints) for deliveries |

### One portal

For one site and one Dataverse environment, use `Site` and `Dataverse`. Replace the example values
with the ones from [your portal](guides/installation.md#2-the-portal).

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

- Unknown or misspelled settings prevent startup. So does configuring an unregistered service or caller.
- Use `hh:mm:ss` or `d.hh:mm:ss` for durations. A single string can stand in for a list of one item.
- Portaqor rereads secrets when configuration reloads. Restart after other changes or when your source
  cannot reload, as with environment variables. See [credential rotation](guides/certificate-replacement.md).

### Environments and sites

For multiple portals or environments, replace `Dataverse` and `Site` with named entries under
`Environments` and `Sites`. Each site's `Environment` must match an environment name.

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
| `Dataverse:Url`, `Environments:{name}:Url` | Required | HTTPS address of the environment without a path |
| `Dataverse:Name` | `main` | Name of the only environment |
| `Environments:{name}:Primary` | `false` | Set to `true` for exactly one of several environments. Portaqor reads staff roles there |
| `Site:Name` | Required | Name in the API path. The name `hooks` is reserved. In `Sites` the key is the name |
| `Environment` | The only one | Required with several environments |
| `WebsiteId` | Required | ID of the website record |
| `PermissionModel` | Required | `Standard` or `Enhanced`. A value that does not match the portal [blocks the baseline](architecture.md#authorization), and the start and `check` warn about it |
| `RequireChildPermissionRoles` | `false` | Inherit the root's web roles for [child table permissions](guides/permissions.md#web-roles-on-child-permissions). Set to `true` to require a matching role on every child that lists roles as well |
| `ActAs` | `Application` | Who asks Dataverse for a contact: the application users, or, with `PortalUser` and only on `Enhanced`, the contact's user. See [enhanced sites](guides/permissions.md#the-permission-model) |
| `Issuer` | Required | Host name that the portal writes into its tokens, without `https://` |
| `Origin` | Required | Page origin without a trailing slash. Use HTTPS except for local HTTP development |
| `ClientId` | Required | Client ID for Portaqor in the portal: 1 to 36 letters, digits or hyphens |
| `PublicKeys` | Required | PEM files with the public key or certificate of the portal, relative to the application. `ExpiresOn` gives the date for a bare key |

Give every site its own issuer and origin. Within an environment, each website ID must also be unique.
Portaqor detects the site's data model. See [matching the portal, page and API settings](guides/implicit-grant.md).

### Database, limits and retention

| Setting | Default | Effect |
| --- | --- | --- |
| `ConnectionStrings:Portaqor` | Required, secret | PostgreSQL database |
| `Database:DirectConnectionString` | The one above, secret | A connection without a pooler, for notifications and application retention tasks |
| `Database:RequirePrivateLogs` | `false` | [Require private PostgreSQL parameter logging](guides/personal-data.md#postgresql-statement-logs) on each new physical connection, including direct connections |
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
| `Decisions:MaxRecordAge` | `01:00:00` | Additional ceiling on shared record grants. Zero disables reuse across operations, jobs and scopes while keeping the usual role and permission caches |
| `Startup:GracePeriod` | `00:01:30` | Wait 1 to 90 seconds for all environments before allowing partial readiness and marking outstanding checks as late |
| `Startup:RequireAllEnvironments` | `false` | Keep `/health/ready` at 503 until all environments pass their startup checks, even after the grace period |
| `Diagnostics:MaxDetailHours` | 24 | Maximum hours for detailed logging from staff or the command line, including existing switches. Zero disables it |
| `Diagnostics:OmitNetwork` | `false` | Omit the truncated network from request refusal and failed staff sign-in logs |
| `Diagnostics:OmitReasons` | `false` | Omit diagnostic text and exception details from the request journal, its completion and refusal logs, and failed staff sign-in logs. Keep codes, counts and references |
| `Retention:Audit` | `180.00:00:00` | How long the audit is kept |
| `Retention:Jobs` | `30.00:00:00` | Finished jobs. [`DiscardData`](guides/personal-data.md#data-of-jobs) removes their input and result earlier |
| `Retention:Problems` | `30.00:00:00` | Denied and failed calls |
| `Retention:Logs` | `Retention:Problems` | Log entries in PostgreSQL. Host log destinations have their own settings |
| `Retention:RefusalCounts` | `Retention:Problems` | Hourly refusal totals. Shortening this below a day can leave gaps on the dashboard |
| `Retention:ScheduleRuns` | `Retention:Jobs` | History of schedule decisions |
| `Retention:Deliveries` | `30.00:00:00` | Deliveries of webhooks. One that is still being tried stays |
| `Retention:EventKeys` | `30.00:00:00` | How long a repeated event is recognized |
| `Retention:RequestKeys` | `1.00:00:00` | How long the receipt protects against duplicate execution. The stored result may [expire sooner](guides/personal-data.md#results-of-operations) |
| `Retention:StreamEvents` | `00:10:00` | How long a page can replay missed live events |
| `Retention:Notifications` | `1.00:00:00` | How long a `OneActiveTab` notification remains available for a claim, from 1 second to 3,650 days |
| `Retention:TemporaryFiles` | `1.00:00:00` | Longest life of a temporary file. Cannot be longer |
| `Retention:VisitorJobKeys` | `1.00:00:00` | How long a visitor can open a finished job |
| `Paused` | `false` | Pauses automatic schedules. Workers process only [released jobs](guides/backup-and-restore.md#after-a-restore), including webhook deliveries |
| `HideDevelopmentHints` | `false` | Hide names in refusals and disable the `explain` endpoint even in Development. Both are always private outside Development |
| `Disabled` | None | Names of operations, jobs and files registrations that this deployment does not offer. See [switch something off](guides/operations.md#switch-an-operation-or-job-off) |

#### Clean up application data

Register a callback with `p.Retention("expired-locks", TimeSpan.FromMinutes(5), DeleteBatchAsync)`.
The callback takes an `IServiceProvider` and a `CancellationToken` and returns a `Task<bool>`.
Resolve services from the fresh scope that each batch receives. Delete a bounded number of expired rows in your own
transaction. Return `true` for a full batch to request another after a short pause. Return `false` to end the round.

Use a unique, stable name and an interval from 100 milliseconds to 3,650 days. The first check runs after that interval
or one minute, whichever comes first. Instances sharing the database use its clock and a PostgreSQL session lock per name.
Only one instance runs a batch at a time. Each attempt uses a direct connection while the batch runs.
A failure logs the task name and exception type and waits for the next round. Other cleanup continues.
Honor cancellation on shutdown or loss of the lock connection. Another instance can take over as soon as PostgreSQL
releases the lock. Make batches safe to repeat if the previous instance stopped before recording completion.

### Proxy

Configure this section if you expose any [public operation or job](#public-operations).

| Setting | Default | Effect |
| --- | --- | --- |
| `Proxy:None` | `false` | Set to `true` only for direct client connections without a proxy |
| `Proxy:KnownNetworks`, `Proxy:KnownProxies` | Empty | Networks such as `10.20.0.0/16`, or addresses, whose `X-Forwarded-For` is trusted |
| `Proxy:ForwardLimit` | 1 | Number of proxies in a row, at most 10 |

Setting `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` prevents startup.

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
| `Live:MaxDecisionAge` | unset | Optional ceiling on cached facts for live checks, zero to one hour. It also caps explicit scope ages. Contact and job checks use the shorter of this value (30 seconds when unset) and `Decisions:MaxAge`. The [shortest followed scope age](guides/live-updates.md#choose-how-often-to-check-a-scope) can further shorten the contact check |
| `Live:RecheckEvery` | `00:00:28` | Stream check interval, 1 to 28 seconds. Presence may need checks sooner. Each scope can set its own schedule. Delivery waits if the check takes more than two seconds past its due time |
| `Live:StreamsPerContact` | 10 | Open streams of one contact on each instance |
| `Live:StreamsPerInstance` | 5000 | Open streams on this instance. With several sites, one site gets at most 75% of them |
| `Live:StreamsPerVisitorAddress` | 3 | Open streams of visitors with one address |
| `Live:TopicsPerStream`, `Live:TopicsPerContact` | 50, 200 | Jobs and scopes that are followed at once, the second by one contact on each instance |
| `Live:SlowReader` | `00:00:10` | How long a write of any answer may wait for its caller, with one second more for each 32 KB (see [large answers](#large-answers)) |
| `Files:MaxMb` | 25 | Largest temporary file |
| `Files:PerContactMb`, `Files:PerSiteMb`, `Files:TotalMb` | 100, 2048, 5120 | Space for temporary files |
| `Files:FilesPerContact` | 20 | Temporary files of one contact, or of all visitors of a site together |
| `Files:RequireScanner` | `false` | True: the service starts only with an `IFileScanner` |
| `Files:Scan` | `00:01:00` | Longest scan of a file, and longest [check](guides/files.md#check-uploads) of a registration |

**Work of systems** (incoming events, catch-ups, outgoing webhooks) takes at most three quarters of the worker slots,
and one source at most half. For about a minute after an instance is lost, its slots still count, so the others can start
more of this work. Limit other jobs with `AtMost`.

### Services

Set `Portaqor:Services:{name}` for each [registered HTTP service](#outgoing-calls).
For example, `p.Service("erp", ServiceSignIn.ApiKey("x-api-key"))` reads `Portaqor:Services:erp:Url`
and `Portaqor:Services:erp:Key`. The browser calls your operation and never needs the service key.

| Setting | Default | Effect |
| --- | --- | --- |
| `Url` | Required | Base address. Plain http only together with `AllowedNetworks` |
| `AllowedNetworks` | Empty | Private networks that the service can be in |
| `Timeout` | `00:00:30` | For each attempt, up to 10 minutes |
| `MaxParallel` | 16 | Simultaneous calls |
| `MaxResponseMb` | 10 | Largest answer |
| `MaxRetries` | 2 | From 0 to 5 extra transport attempts for repeatable requests only |
| `RefreshOnUnauthorized` | `true` | Let the built-in bearer token provider refresh and resend once after 401 |
| `TokenTimeout` | `00:00:10` | Time to obtain a built-in bearer token, one second to ten minutes |
| `TokenReuse` | Until shortly before expiry | Shorten token reuse, from zero to one day. `00:00:00` shares only a request for a token already in progress |
| `LogCalls` | `true` | Log method, status and duration for each call. Warnings and health counters remain active when disabled |
| `SignIn` | Required for `FromSettings` | `ManagedIdentity`, `ClientCredentials`, `ApiKey` or `None`. An unknown value stops the start, and so does a missing setting of the chosen type |
| `KeyHeader` | From `FromSettings("x-api-key")` | Request header for `SignIn` `ApiKey`. `Host`, `Idempotency-Key` and content headers cannot carry a key |
| `Key` | Secret | Nonblank printable ASCII header value for `ApiKey` |
| `ClientId`, `TokenUrl`, `Scope` | | For `ClientCredentials`. `ManagedIdentity` needs `Scope`, and `ClientId` for a user-assigned identity |
| `ClientSecret`, or `Certificate:File` and `Certificate:KeyFile` | Secret | For `ClientCredentials`, exactly one of them |

[`ServiceLimits`](#outgoing-calls) in code replace the defaults of `Timeout`, `MaxParallel`, `MaxResponseMb`, `MaxRetries`, `RefreshOnUnauthorized`, `TokenTimeout`, `TokenReuse` and `LogCalls`.

### Callers

`Portaqor:Callers:{name}`, for each registered caller:

| Setting | Default | Effect |
| --- | --- | --- |
| `KeyHashes` | | For `ApiKey`: `sha256:` and the SHA-256 of the key in hex. Never the key itself |
| `Secrets` | Secret | For signatures. Standard Webhooks need `whsec_` and Base64 of 24 to 64 bytes |
| `Issuer`, `Audience`, `ClientIds` | | For `OAuth`. All are required. Client IDs are case-sensitive except for GUIDs |
| `TenantId` | From the issuer | For `OAuth` with Entra ID, when the issuer does not contain it. Case-sensitive except for GUIDs |
| `PublicKeys` | From the issuer | For `OAuth` without access to the issuer |
| `BodyKb` | 1024 | Largest body |
| `ReceiveTimeout` | `00:00:30` | Time to accept the event, one second to five minutes. The worker has a separate time limit |
| `SignatureWindow` | `00:05:00` | Maximum difference from a signed timestamp, one second to five minutes |
| `LogReceipts` | `true` | Write a line for each accepted event. Turn this off to omit receipt logs. Warnings and refusal counts remain active |
| `PerMinute` | 6000 | Calls for each instance |

All configured `KeyHashes` or `Secrets` work at once during [rotation](guides/certificate-replacement.md). Hash a key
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
| `Attempts` | 10 | Number of attempts for each new delivery or manual resend, 1 to 10 |
| `RetryDelay` | Increasing waits | A fixed delay between attempts, one second to one day |
| `MaxAge` | `3.00:00:00` | Stop automatic delivery after this age of the job, one second to three days. This also applies to paused deliveries when they resume |
| `PauseAfterFailures` | 20 | Consecutive failures before pausing this receiver, 2 to 1000 |
| `PauseAfter` | `01:00:00` | Minimum time since the first consecutive failure, zero to three days. A pause requires both thresholds |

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
- Use `is null` only on a readable column without column security. A hidden value can look empty.
  For example, hiding an expiry date could make an expired grant appear permanent.
- `create` allows new rows below a parent that the path reaches. Name the parent with `Under`.
- A path has at most 15 joins. A hierarchy with more than 900 rows is refused.
- In .NET's `Development`, unless `HideDevelopmentHints` is set, call `POST /v1/{site}/explain/{operation}` in place of `/operations/` to see which part of the
  rule decided. It runs no handler.

### Staff page

`Portaqor:Admin`, required with `AddAdmin()`:

| Setting | Default | Effect |
| --- | --- | --- |
| `PublicUrl` | Required | Address of the service, without a path. The page is at `/admin` |
| `TenantId`, `ClientId` | Required | App registration in Entra ID |
| `ClientSecret`, or `Certificate:File` and `Certificate:KeyFile` | Secret | Exactly one of them |
| `Authority` | Entra ID of the tenant | Another issuer, for tests |
| `Scopes` | `openid`, `profile` | Requested at sign-in. Include `openid` for the ID token |
| `TelemetryUrl` | None | Link to your telemetry, with `{trace}` or `{reference}`. Leave credentials out of the URL |
| `IdleTimeout` | `08:00:00` | A staff session ends this long after the last action, from 5 minutes to 8 hours. No session lasts longer than 8 hours. Set for example `01:00:00` when people use shared computers |
| `SessionLifetime` | `08:00:00` | Maximum session age since sign-in, from 5 minutes to 8 hours. A shorter value also applies to existing sessions |
| `RoleCache` | `00:05:00` | Reuse a role for reads for up to 5 minutes. The data API also caps this at a minute. Zero asks every time |
| `OfflineRoleAge` | `01:00:00` | Oldest role to accept for viewing or stopping work when a fresh check fails, up to 1 hour. Zero denies this fallback. Set `RoleCache` to zero too to check every read |
| `ViewerPages` | All | Pages the Viewer role can read. The same restriction applies to [staff data](#staff-data) |
| `DisabledActions` | None | Actions to refuse even for an administrator, or `*` for read-only access including no exports. Sign-out stays available |
| `ExportRows` | 10000 | Newest matching rows in one CSV or JSON export, from 1 to 10000 |
| `RequireReason` | `false` | Every change needs a reason, such as a ticket number |
| `RecordLinks:<table>` | None | Address of a row of this table in another system. `{id}` is required, `{environment}` is optional |
| `DataAudience` | None | Opens the [read-only data](#staff-data) below `/admin/data` for tokens with this audience |
| `DataLists` | All | Lists to expose when `DataAudience` is set. Other addresses return 404 |
| `DataPageSize` | 500 | Maximum rows on one data list page, from 1 to 500. The default request size is the smaller of this and 50 |
| `DataAdminsOnly` | `false` | Require the Admin role for every staff data request |
| `AdminRoleId`, `ViewerRoleId` | Roles of Portaqor's solution | IDs of the Dataverse roles for staff, from the [solution](../deploy/dataverse-solution/README.md) |

For example, `Portaqor:Admin:RecordLinks:smp_order` can be `https://desk.example.com/orders/{id}`.

Use one name or a list of names. Names are case-sensitive. An unknown or repeated name stops startup.

- `DataLists` accepts `overview`, `jobs`, `job` (one job and its history), `audit`, `problems`, `incoming` and `webhooks`.
- `ViewerPages` accepts those names plus `schedules`, `reference`, `logging`, `temporary` and `sessions`. Include `overview`
  for the usual landing page. Other pages return 403 for a viewer. These settings apply to whole pages and addresses. Fields can appear on more than one page. For example, `reference` can also show audit entries and problems.
- `DisabledActions` accepts `job.cancel`, `job.retry`, `job.resubmit`, `job.release`, `schedule.run`, `webhook.pause`,
  `webhook.resume`, `webhook.send_again`, `session.end`, `log.detail`, `log.end`, `audit.export` and `problem.export`.
  Denied attempts are audited. This policy applies to the staff site. Restrict command-line access separately.

#### Staff data

Another support tool can read what the staff pages show. Without `DataAudience` these addresses do not exist.

1. Register an API in the tenant of the staff page, with access token version 2. Set `DataAudience` to its application ID.
2. Give the tool a permission for this API. A tool that signs in as itself needs an
   [app role](https://learn.microsoft.com/entra/identity-platform/howto-add-app-roles-in-apps) that an administrator has
   granted. One that acts for a signed-in user needs a scope. Portaqor refuses a token with neither. Their names do not matter.
3. Let the tool ask for an access token for this API and send it as `Authorization: Bearer <token>`.
4. Give the user, or the application user of the tool, the role **Portaqor Viewer** or **Portaqor Admin** in the
   primary Dataverse environment. A removed role counts within one minute.

| Address | Answer |
| --- | --- |
| `/admin/data/overview` | Totals, connections, named services and what to check. Filters: `environment`, `site` |
| `/admin/data/jobs`, `/problems`, `/audit`, `/webhooks`, `/incoming` | `{ "items": [...], "next": "<id>" }`, newest first. The filters have the names in the address of the page |
| `/admin/data/jobs/{id}` | One job with its timeline, steps, inputs and log. Sizes stand in for contents. `totals` tells how many rows of each list are stored |

`limit` is 1 to `DataPageSize`, normally 1 to 500 with 50 by default. Send `next` as `before` for older rows. An unknown filter gets 400, so a typing
error never returns more than you asked for. The addresses only read, use no session and send no CORS headers. Call
them from a server. Reads are not in the audit. Refused requests are in the log of the host. The rows hold contact IDs, so treat them as [personal data](guides/personal-data.md).

## Commands and health

Run commands through your host, for example `dotnet ServiceDesk.dll check`. Put host settings before
the command as `--key=value` or `--key value`. With no command or with `serve`, the host serves requests.
Exit codes are 0 for success, 1 for failure and 2 for invalid command syntax.

| Command | Effect |
| --- | --- |
| `upgrade [--service-role NAME]` | Creates or updates Portaqor's tables in a database that exists, and gives the named PostgreSQL role the rights that the service needs |
| `check [--public-url URL]` | Checks settings, registrations, database and Dataverse, and lists open or public registrations and what [`Disabled`](guides/operations.md#switch-an-operation-or-job-off) switches off. Lines with `error:` and `warning:` say what is wrong. Only errors change the exit code. With the address that pages call, it also [checks the settings of the portals](guides/troubleshooting.md#check-the-settings-of-the-portal) |
| `contract --out FILE [--site NAME]` | Writes the names and types of the registrations [for TypeScript](#types-for-typescript) |
| `contact export ID [--dataverse-environment NAME]` | Exports [contact data](guides/personal-data.md) as JSON, including temporary file metadata |
| `contact erase ID [--dataverse-environment NAME]` | Cancels the jobs of a contact and erases the stored data |
| `work list` | Lists unfinished work after a restore |
| `work release --site NAME --type TYPE` | Lets this work run while `Paused` is set |
| `work discard --site NAME --type TYPE --before TIME` | Cancels unreleased, unfinished jobs created before the [restore cutoff](guides/backup-and-restore.md#after-a-restore) |
| `log detail contact\|operation\|job VALUE [--hours N] [--dataverse-environment NAME]` | Detailed logs for one hour, or up to `Diagnostics:MaxDetailHours` |
| `log detail end ID` | Ends them early |

Review warnings about [child permissions](guides/permissions.md#web-roles-on-child-permissions) even when `check` succeeds.
They identify sites and tables where explicit child roles differ from the root's roles.

Select Dataverse with `--dataverse-environment`. Commands reject `--environment` after the command name
because the .NET host interprets it as its runtime environment. Run [`upgrade`](guides/upgrade.md)
before starting a new version. An incompatible database prevents startup.

### Types for TypeScript

`contract --out contract.d.ts` writes one exported interface `Contract` with the operations, jobs, scopes, conversations, messages and shared states
of the host, and the types that pages use. It runs offline without a database connection string, Dataverse address,
portal keys, service addresses or sign-in credentials. It validates browser registrations and `Disabled`. Run `check`
separately before deployment for runtime settings and dependencies. Your own startup code still runs, so supply settings
that your modules use to decide what to register. The same registrations always give the same file. Keep it with the
page and let a build [compare it](guides/browser-integration.md#check-a-page-against-its-host).

- `states` lists announced state names with value type `never` by default, for example `{ 'editing': never }`.
  Use `keyof Contract['states']` for the names. The client checks `onState` against them. A change contains only a scope, key and name.
  To describe a value type that you intend to publish, set `ExportValueType = true` in the `StateOptions` of that registration.
  This includes the types of its fields in the file. It leaves the event unchanged. A type used in an operation result or message
  still appears there. The file omits `ServerState` registrations and states with `AnnounceChanges = false` entirely.
  Requesting `ExportValueType = true` on either fails validation before Portaqor writes a file.
- The types are those of the JSON. An input has `?` where a page may leave a field out, and `null` where the type allows it. Enums are their
  names, and IDs, dates and times are `string`. A type that pages send and receive in different forms has two names, such as `Line` and `LineInput`.
- `conversations` lists each scope that offers [temporary conversations](guides/presence.md#talk-on-a-record).
  Its `input` checks `send`, and its `data` describes what each entry contains. Mount one named scope to use `view.conversation`.
- Operations that return a file have the result `Blob`. The operations of [`Files`](#files) are in the file too.
- A job without `StartableByPages` has the input `never`. Pages can follow it. The contract omits types used only to start these jobs.
- Add `.Progress<ImportProgress>()` to a job to type the optional `data` in its progress reports. Pass an `ImportProgress` as
  `JobProgress.Data` or leave the data out. The worker checks the type before storing the report. Without a declaration, `data` stays `unknown`.
- A type with a JSON converter of your own is `unknown`. Rules of data annotations, such as a length, are not in the types.
- What [`Disabled`](guides/operations.md#switch-an-operation-or-job-off) switches off is left out. By default registrations of all sites are in one file.
  With `contract --out contract.d.ts --site customers`, the file contains only operations, jobs and scopes available on that site,
  their types and related messages, conversations and shared states. A shared job that this site can only watch has input `never`.
  Messages without a scope remain available. If there are no configured sites, the command knows the site names from
  `OnSites` and `SharedWith`. Set `Portaqor:Site:Name` to select a site in a host with no such declarations.
  This choice controls generation only. Every call still needs authorization.

### Health endpoints

Use [separate probes](guides/operations.md#health) for restarts, traffic and dependency monitoring.

| Address | Answer |
| --- | --- |
| `/health/live` | 200 while the process runs |
| `/health/started` | 503 until startup checks complete, for `Startup:GracePeriod` at most once PostgreSQL has answered. After that an environment that does not answer no longer matters. The [container image](../deploy/README.md) and whatever waits for the container use it |
| `/health/ready` | 503 until startup checks complete and, for an API instance, the event reader has its first position and the database knows any job types with end work. By default the host can report 200 with one checked environment after `Startup:GracePeriod`. Set `Startup:RequireAllEnvironments` to wait for them all. Without any checked environment it stays at 503. The unchecked ones are named at `/health/dependencies` |
| `/health/dependencies` | 200 or 503, and `{ "dataverse": "available", "postgresql": "unavailable" }`, with `staff-sign-in` when the staff page uses a certificate. Dataverse counts as unavailable if either application user gets no response to `WhoAmI`. A throttling response still counts as a response. While startup checks are open, the answer has `"checks": "waiting"`, or `"checks.<environment>": "waiting"` for each unchecked environment if there are several. It becomes 503 when they are still open after `Startup:GracePeriod`, so an ordinary start causes no alert. The entry disappears when the checks succeed. Use only for monitoring |

## HTTP API

Portal pages normally use the [browser client](../src/client/README.md). If you make requests directly,
use the configured site name in the path. See [idempotency keys](#repeated-requests) before retrying a write,
[errors](#errors) for response codes and [live stream](#live-stream) for event delivery.

### Endpoints

| Call | Purpose |
| --- | --- |
| `POST /v1/{site}/operations/{name}` | Runs an operation. Answers 200 with the result |
| `POST /v1/{site}/jobs/{name}` | Starts a job. Answers 202 with `{ "id": "…" }`, or 200 with the job that [runs already](#one-job-at-a-time) |
| `POST /v1/{site}/job-starts/{type}` | [Looks up an earlier start](#recover-a-job-start) by its original key without starting another job |
| `GET /v1/{site}/jobs` | Jobs of the contact as `{ "items": [ … ] }`: unfinished ones and those of the last 24 hours, newest first, at most 50. Takes [filters](#find-own-jobs) |
| `GET /v1/{site}/jobs/{id}` | [State](#job-states) of a job |
| `POST /v1/{site}/jobs/{id}/cancel` | Asks a job to stop. The body is `{}`. Answers 202, also when it has ended |
| `POST /v1/{site}/jobs/{id}/input` | Sends `{ "name": "approval", "value": { … } }` to a job. Answers 202, or `conflict` when it has ended |
| `POST /v1/{site}/events` | Opens the [live stream](#live-stream) |
| `POST /v1/{site}/notifications` | [Claims notifications or settles leases](#claim-and-acknowledge-notifications) for the signed-in contact |
| `POST /v1/{site}/conversation` | [Read, send, mark or end a conversation](#conversation-requests) on a followed key |
| `POST /v1/{site}/presence` | Sets the [details](#details-of-presence) of the signed-in contact in scopes that the page follows. Answers 204 |
| `POST /v1/hooks/{caller}/{event}` | [Incoming call](#incoming-calls) of a system |

### Find own jobs

`GET /v1/{site}/jobs` is the only request with a query. Each parameter is optional, can occur once and leaves out the jobs that do not fit.
Any other parameter or form is `invalid`.

| Parameter | Jobs |
| --- | --- |
| `type=order.export` | Of this type. A type that does not exist finds none |
| `record=smp_order:0197a3c2-77d0-7e02-b1c4-90e5d2a8f613` | About this row: logical name of the table, colon, ID |
| `unfinished=true` | That have not ended |

### Request headers and body

This example uses the [sample host's `case.update` input](#editing-and-deleting-a-case). The page first
reads the case and copies its `@version` into `version`.

```http
POST /v1/customers/operations/case.update HTTP/1.1
Host: api.example.com
Origin: https://portal.example.com
Authorization: Bearer <portal token>
Portaqor-Client: 1.1.0
Idempotency-Key: 5f0d8c1e-2b7a-4c93-a6e1-9d3b7f2c8a40
Content-Type: application/json

{ "caseId": "0197a3c2-5b1e-7c44-9d3a-2f6b8e0c1a57", "title": "Broken pump", "description": "No water", "version": "W/\"123\"" }
```

| Header | Needed | Content |
| --- | --- | --- |
| `Authorization` | By contacts | `Bearer` and the token of the portal. Never in the address, a cookie or the body |
| `Portaqor-Client` | Always | Version of the client. The service accepts 1.1.x and 1.0.x, including pre-releases |
| `Idempotency-Key` | For operations that write and for job start, recovery, cancel and input | Contacts: 16 to 128 letters, digits, `-` or `_`. Visitors: 32 random bytes as 43 characters of Base64url |
| `Portaqor-Job-Key` | By visitors, for their job | The idempotency key that started the job. It opens only this job, and never together with a token |
| `Portaqor-Info` | No | [Declared fields](#context) as a JSON object of texts, at most 2 KB. Characters beyond ASCII as `\uXXXX` |

| Request | Rule |
| --- | --- |
| Body | `application/json` in UTF-8. With a file, `multipart/form-data`: the part `input` first, as `application/json`, then `file` |
| Time | JSON must arrive within `Limits:Duration` or the request returns 503 |
| Memory | The server reads up to 64 MB of JSON bodies concurrently. Individual callers and visitors have smaller shares. Exceeding a limit returns 429 or 503 |
| Visitors | On `events` and `cancel` at most 4 KB |
| Address | A query string is refused, except the [filters](#find-own-jobs) of the job list |
| Origin | Use an origin configured for the site. Same-origin requests may omit `Origin`. Send no cookies. An incorrect origin or unknown site returns 403 |
| Unknown names | 401 without a token, 403 with one, as for missing access. In .NET's `Development`, unless `HideDevelopmentHints` is set, the `title` of the answer says that no operation or job has this name, or why pages cannot use it |
| Answers | `Cache-Control: no-store`. A page can read `Retry-After` and `Content-Disposition` |

### Repeated requests

#### When to reuse an idempotency key

Generate one `Idempotency-Key` for each intended change. If the connection drops, retry the **same request**
with the same key, fields and file. A write can finish after the page disconnects. A fresh key would let
the handler run again.

For uploads, keep the same file name and bytes on a retry. Operations that read the full file and jobs
registered with `Public` compare the file bytes. Renaming a file alone can return the original result.
Other jobs also compare the stored file name and reject a different one with `key_reused`.

Portaqor tracks a key per site, contact and operation for [24 hours by default](#database-limits-and-retention).
For public visitors the random key itself distinguishes requests. Use a fresh cryptographically random key
for each change, including signed-in calls. Keep it out of logs. Portaqor uses the key to authenticate the
input and upload digests in the request table with HMAC-SHA256. A predictable key defeats that protection.
Stored results, job inputs and temporary files have [separate retention rules](guides/personal-data.md).

#### What a retry returns

| The first call | The repeated call gets |
| --- | --- |
| Succeeded | The same result |
| Succeeded, but the result is larger than 64 KB, was a file or [is discarded](guides/personal-data.md#results-of-operations), or the row is deleted | Status 200 with the code `already_done` |
| Failed before anything could have changed | A new attempt with the same key |
| Still runs | `in_progress` |
| Failed or stopped after something could have changed | `outcome_unknown`. Nothing is repeated |
| Had other content | `key_reused` |

- Portaqor checks a contact's permission before returning a stored result. For public operations and
  job starts it checks that the contact is still active. Neither contacts nor visitors have to pass
  the public rule or bot check a second time.
- On `outcome_unknown`, check the current record and original reference before deciding whether another write is safe.
- The browser client tells for every failed call whether the work may be done, with [`error.outcome`](../src/client/README.md#errors). A write
  is `not_done` before its first send and after a refusal, `conflict`, `limited` or `unavailable` with `Retry-After`, unless an earlier attempt lost its answer.
- `already_done` has the members of an error: `type`, `title` (`OK`), `status`, `code` and `reference`.

#### Recover a job start

If the page lost the response to `POST /v1/{site}/jobs/{type}`, send `POST /v1/{site}/job-starts/{type}`
with the same registered job type, the original `Idempotency-Key` and a JSON body of `{}`.
A signed-in contact sends the portal token. A visitor sends the same starting key in both
`Idempotency-Key` and `Portaqor-Job-Key`, without a token. Keep these values out of URLs and logs.
The lookup requires neither the input nor the uploaded file and never starts a job.

The server checks whether the caller can still watch the job. An authorized lookup of a committed
start returns `200` with `{ "id": "…" }`. A `204` response has no body and means no matching
start was found for this caller, site and type. The start may still be in progress or its key may have
expired under [`Retention:RequestKeys`](#database-limits-and-retention), normally after 24 hours.
Check the outcome before starting new work. The [browser client](../src/client/README.md#resume-a-job)
uses this lookup for a saved pending start.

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
| 400 | `invalid` | Invalid input or header. Check `errors` for field messages. A Dataverse plug-in refusal can also return this code |
| 401 | `sign_in` | The token is missing, expired or not accepted |
| 403 | `denied` | Not allowed, **or the row does not exist** |
| 409 | `conflict` | The row has changed meanwhile, the job has ended, or [another job](#one-job-at-a-time) does the same work |
| 409 | `in_progress` | The same request is still running |
| 409 | `outcome_unknown` | The change may have succeeded. Read the current state before deciding whether to try again |
| 413 | `too_large` | Body or file too large |
| 415 | `wrong_type` | Content type or file type not accepted |
| 422 | `key_reused` | The idempotency key was used with other content |
| 429 | `limited` | Too many calls. `Retry-After` says when to try again |
| 500 | `failed` | Something went wrong in the handler |
| 503 | `unavailable` | A dependency is unavailable or Dataverse is overloaded. When `Retry-After` is present, wait and resend the same request |

Pages receive validation messages you expose with `InvalidField` or `InvalidFields`, and the `reason` and `details` that a handler names for 4xx responses and [job state](#job-states). Other exception messages and Dataverse
details stay out of the response. Staff can [trace the reference](guides/operations.md#logs-and-the-reference-number).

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

Keep the most recent event `id` as the stream position. Supply it as `after` on reconnection.
Without a position, the stream starts at the reader's current position.
A signed-in page can send empty job and scope lists to follow only contact messages and site broadcasts.
Include `"notices": true` to receive empty wake-up events for active-tab delivery, including on JSON polls.
Omitting this flag keeps those hints out of live delivery and replay. The browser client sets it automatically
while at least one view has a nonempty `notifications` list.
A visitor follows exactly one job, with its key, and no scope. An allowed visitor job also receives `AllTabs` broadcasts.
The answer is a stream of [server-sent
events](https://html.spec.whatwg.org/multipage/server-sent-events.html).

| Event | Data | Meaning |
| --- | --- | --- |
| `ready` | `refused`, `present`, `page` | Read current state on opening. `refused` contains zero-based indexes of denied topics, jobs first, then scopes. `present: true` says that the contact [counts](guides/presence.md) in a followed scope, so keep the stream open while the tab is hidden. `page` names this page for its [details](#details-of-presence), if a followed scope takes them. `shown: true` says that [lists of shown jobs](#shown-jobs) follow |
| `reset` | `reason`: `position` or `delayed` | Events may be missing. Read the current state |
| `job` | `id`, `state`, `version`, `percent`, `step`, `data`, `dataOmitted`, `can` | A job has changed. `can` is there only when nobody can cancel any more. Ignore an older `version`. `data` is the last progress data. If its JSON exceeds the job's live data limit (1 KB by default), the event has `dataOmitted: true` instead, and the [state of the job](#job-states) has the data. Without either there is no data |
| `changed` | `scope`, `key` | The row has changed. Read it |
| `state` | `name`, `scope`, `key` | Shared state has changed. Read it |
| `presence` | `scope`, `key` | A contact came to the key, left it or shows other details, in a scope that [announces this](guides/presence.md#keep-the-count-current). Read the count |
| `shown` | `scope`, `key`, `type`, `job`, or `lists` | A job that a scope [shows](#shown-jobs) has changed |
| `message` | `type`, `scope`, `key`, `data` | A registered message. Contact messages and site broadcasts omit `scope` and `key` |
| `notice` | `{}` | Check for [pending notifications](#claim-and-acknowledge-notifications). The hint contains no message or audience data |
| `end` | `reason`: `time`, `permission` or `restart` | The stream ends. Open the next one with the last position |

The server sends an `: alive` comment every 15 seconds and rechecks access about every 30 seconds by default.
Events can arrive twice. The default [retention period](#database-limits-and-retention) is 10 minutes.

- A `position` reset means the server cannot replay the requested history. Reread the current state
  and continue from the new position.
- A `delayed` reset means older events can still arrive. Reread while delayed and once more when the
  stream catches up. The browser client calls `onReset` while delayed and `onReady` after recovery.
  A later `ready` that only advances the replay position does not trigger another refresh.

If a proxy buffers the stream, send `Accept: application/json` for an immediate response.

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

The answer also has `"present": true` when the contact can count in a followed scope by polling while hidden. A page that keeps asking says so with
[`presence=1` or `presence=2`](guides/presence.md#when-counts-change).

### Shown jobs

A scope with [`ShownOn`](guides/jobs.md#show-a-running-job-to-others) tells its followers about the unfinished jobs of the record.
Soon after `ready` with `shown: true`, one `shown` event has the `lists`, including empty ones, with up to `listLimit` jobs per type and record (default 50). They replace everything that the page knew. Later lists
replace only the topics and types that they name, and each change of a job is an event of its own.

```json
{ "lists": [ { "scope": "order", "key": "0197a3c2-77d0-7e02-b1c4-90e5d2a8f613", "type": "order.export", "jobs": [] } ] }
```

```json
{
  "scope": "order", "key": "0197a3c2-77d0-7e02-b1c4-90e5d2a8f613", "type": "order.export",
  "job": { "id": "0197a3c2-5b1e-7c44-9d3a-2f6b8e0c1a57", "state": "running", "version": 3, "percent": 40, "startedBy": "0197a3c2-1111-7e02-b1c4-90e5d2a8f613" }
}
```

- `state` is `queued`, `running`, `waiting` or `ended`. Remove an ended job, and ignore an older `version`. How it ended is not told.
- `percent` is missing before the first report. `startedBy` is a contact ID, only in a scope with `TrackPresence(includeContactIds: true)` and
  only for a job that a contact started, unless `ShownOn` disables it with `includeStarter: false`.
- A list has at most the 50 oldest jobs of its type.
- A JSON answer has the same complete lists in `shown`, and no `shown` events.
- A follower without the right to the jobs gets none and is not told so. When the right ends, the stream ends with `permission`, and the page opens the next one without them.

### Conversation requests

The host registers `Conversations<T>(keep, idle)`. The optional third argument is a `ConversationOptions`
or a function from `ConversationAddress` to options. It receives `Environment`, `Site`, `Scope` and
`Key`. Invalid static options prevent startup. A null result or invalid options from the function
deny the request. See [choosing by key](guides/presence.md#choose-who-sees-earlier-messages).

| Server option | Default and choices |
| --- | --- |
| `History` | `ConversationHistory.SinceJoin` by default. It hides earlier entries and counts on every reply. Sequences start at 1 for each visit. Choose `Retained` to show the backlog |
| `Invitation` | `ConversationInvitation.JoinWhenInvited` by default. With `SinceJoin`, use `JoinOnFirstUse` to omit messages sent before the invitee opens, reads or sends in that private conversation |
| `KeepAtMost`, `IdleAtMost` | Optional tighter limits for a key. The registration supplies both limits when omitted. Set either from one message or one second up to the registered maximum |
| `Audience` | `ConversationAudience.Both`, `EveryoneOnly` or `PrivateOnly`. With `PrivateOnly`, a read without `viewers` still discovers viewers and private groups but returns no public conversation |
| `End` | `ConversationEnd.Participant`, `Starter` or `Automatic`. Automatic refuses manual ends. The idle time, last departure and erasure always apply |
| `MinParticipants` | 1 to `MaxViewers`, default 1. Once messages exist the room ends below this many active participants. A private room must select at least this many viewers, including its starter |
| `RequireAllRecipients` | False. For a private send one other selected viewer must be present. Choose true to require all selected viewers |
| `ShowTime` | True. False omits entry times from page responses |
| `TrackUnread` | True. False disables marks and returns zero unread messages |
| `MaxMessageBytes` | 1 to 4096 UTF-8 bytes after validation, default 4096 |
| `MaxViewers` | 1 to 1000. Above this many viewers on the key, requests fail with `limited`. Default 1000 |
| `MaxPrivateParticipants` | 2 to 20 including the starter, default 20 |
| `CanOpen`, `RememberEndFor` | [Decide whether a room can reopen](guides/presence.md#keep-consent-and-end-a-conversation-from-the-host) with the previous end and ender for the same key and group. Off by default |
| `OnChange`, `ChangeRetention` | Receive committed lifecycle callbacks. Retry undelivered changes for one second to one day, default one day |
| `AllowServerEnd` | False. Enables `context.Live.Conversations.EndAsync` for one room or every room on the key |
| `ResolveAuthors` | False. Enables `AuthorsAsync` to identify visits that sent messages until the room ends |
| `ResolveParticipants` | False. Enables `ParticipantsAsync` to identify all participating visits, including readers and people who left, until the room ends |
| `MaxPrivateConversations` | 1 to 50 simultaneous private groups started per contact on this key, default 50 |

Opening a private group requires its starter and at least one other viewer. `PrivateOnly` requires
`MaxViewers >= 2` and `MinParticipants <= MaxPrivateParticipants`. `Both` still allows public
conversations if either limit prevents opening a private group. You can reuse numeric limits such
as `MaxPrivateConversations` on public keys. Setting `RequireAllRecipients = true` or
`Invitation = ConversationInvitation.JoinOnFirstUse` requires a policy that permits opening a
private group. Both choices are invalid with `EveryoneOnly`. `JoinOnFirstUse` also requires `SinceJoin`.

Send `scope`, `key` and `action` to `POST /v1/{site}/conversation`. Omit `viewers` for everybody.
For a private conversation give the same set of viewer references on each call, including 1 to 19
others, within the host's limits. Portaqor adds your own reference if missing.
Conversations stay on one site even for a scope shared with other sites. All actions share the
`Limits:PerMinute` allowance for conversations per contact, site and instance (60 by default). This
includes automatic reads. The server answers `429 limited` with `Retry-After` when you reach it.

| Action | Other fields and effect |
| --- | --- |
| `read` | Join an existing conversation without creating one. Optionally send the previous `revision` and your previous `me` as `seenAs` together |
| `open` | Join or reserve a conversation before sending. At creation every selected viewer must be present |
| `send` | `id`, a new UUID in `request` and the registered value in `data`. Reusing a request UUID for the same sender and conversation adds nothing |
| `mark` | `id` and the last sequence seen on this visit in `through`. An earlier mark cannot undo a later one |
| `end` | `id`. Delete messages, marks and request IDs for all participants |

Every success returns the current `id` or null, your reference in `me`, the current `viewers`, up to
100 private groups that include you in `private` and an opaque `revision` when available. A full
answer also has `unread` and `entries`. Each entry has `sequence`, `from` (the sender's viewer
reference), `data` and by default `at` (the UTC database time as an ISO 8601 string). Order by
`sequence` even if two timestamps agree. Retrying preserves the first accepted entry's timestamp.

A private send with no other selected viewer present gives `409 conflict` with `reason: "viewer_left"`.
With `RequireAllRecipients` that also applies to a partially present group. A conversation that already
ended instead gives the ordinary stale ID conflict. A send before enough participants join a reservation
gives `409 conflict` with `reason: "too_few_participants"`. A reservation can wait for others until its
starter and all joined participants leave or it reaches its idle limit.

A conditional read with a matching `revision` and `seenAs` can return `unchanged: true` in place
of `entries` and `unread`. Reuse those two fields only for the same `me`, `id` and `revision`.
Always refresh `viewers` and `private`. The client does this in memory and shares overlapping
reads on the same handle until the next write. Every read checks access and presence.
A stale conversation ID or missing presence lease
gives `conflict`. A refused contact or scope gives `denied`. See [the browser example](guides/presence.md#talk-on-a-record).

### Unread conversations on one key

Send only `scope` and `key` to `POST /v1/{site}/conversation/unread`. The response contains `all`,
the unread count for everybody's room, and `private`, up to 100 active groups including you.
Each group has `viewers` (the same opaque references a conversation read returns) and `unread`.
An absent or disabled common room counts as zero. Only retained entries from others that you can
read after your last mark count. With `SinceJoin`, an unjoined room or invitation counts as zero.

This request checks the same contact, grant, site, visit and conversation policy as an ordinary
read. It returns no entries, joins no room and leaves all marks and expiry times untouched.
With `TrackUnread = false` it returns `denied`. It has its own `Limits:PerMinute` allowance per
contact, site and instance, separate from reading, sending and marking. See
[one summary per record](guides/presence.md#check-unread-counts-on-one-record).

### Details of presence

In a scope with [`Details`](guides/presence.md#show-who-does-what), a page says more about its contact with `POST /v1/{site}/presence`. It needs the
contact's portal token and the [usual JSON headers](#request-headers-and-body).

```json
{
  "page": "0197a3c2-5b1e-7c44-9d3a-2f6b8e0c1a57",
  "scopes": [
    { "name": "order-form", "key": "0197a3c2-77d0-7e02-b1c4-90e5d2a8f613", "details": { "part": "address" }, "age": 0 }
  ]
}
```

- `page` comes from `ready`, or from the JSON answer to `presence=1` or `presence=2`. A page that keeps asking repeats it as
  `Accept: application/json; presence=1; page=…`. Each new stream has another one, and the page sends its details again after every `ready`.
- `details` of `null` takes them back. `age` says how many milliseconds ago the user did it, so an older tab that reconnects does not win.
- Scopes without `Details` are ignored. If none has them, the answer is `invalid`.
- `denied` means that the rule of a scope refused the contact, `conflict` that the contact does not follow one of the scopes at the moment.

### Claim and acknowledge notifications

Send `POST /v1/{site}/notifications` with the signed-in contact's portal token and the
[usual JSON headers](#request-headers-and-body). A visitor job key cannot claim a notification.
Only claim while the page is visible and focused. Check when the stream is ready, on a `notice` hint
and on return to the page. Check periodically as well, since the hint can fall outside stream history.

```json
{
  "subscriptions": [
    { "type": "inbox.reminder" },
    { "type": "review.due", "scope": "case", "key": "0197a3c2-77d0-7e02-b1c4-90e5d2a8f613" }
  ]
}
```

List at most 50 subscriptions. Give the registered type name, plus both `scope` and `key` for a scoped
notification. The server ignores unmatched combinations and checks the current audience and scope
permissions before granting a lease. A scope it cannot verify is omitted. Each successful request
returns `200` with at most eight notifications. An empty `notifications` array means nothing is
available to this request.

```json
{
  "notifications": [
    {
      "deliveryId": "0197a3c2-7f02-7d01-81e7-4964ee37e201",
      "lease": "0197a3c2-8000-7b11-87f0-81d6a11b5421",
      "type": "inbox.reminder",
      "data": { "unread": 2 }
    }
  ],
  "leaseSeconds": 30
}
```

Scoped items also include `scope` and `key`. A `deliveryId` identifies the notification and can be
the same for multiple recipients. To recognize a repeated delivery, keep it per site and contact.
Use the current `lease` UUID for the following requests to the same endpoint. For example, after
handling the reminder, send this body.

```json
{ "acknowledge": ["0197a3c2-8000-7b11-87f0-81d6a11b5421"] }
```

| Optional array | Effect for the current lease on this site and contact |
| --- | --- |
| `acknowledge` | Mark handling complete for this contact |
| `release` | Allow another claim before the lease would expire |
| `renew` | Extend the lease while a handler is still working |

Use at most 50 nonzero lease UUIDs across the three arrays together, with no duplicates.
Exceeding either limit or repeating a lease returns `400`.
The server checks that the contact is active and settles leases before claiming more work.
Omit `subscriptions` to settle leases only. An expired, released or acknowledged lease cannot
affect a new claim. If a response is lost, the lease can expire and the same notification
can return with a new lease. Check for duplicate effects in the application. Notifications expire
independently of stream replay, after 24 hours by default.

## Test host

The package `Portaqor.Testing` runs your registrations in the real host, in the process of a test. See the
[testing guide](guides/testing.md). It needs exactly its own version of `Portaqor`. Don't deploy it.

`PortaqorTestHost.StartAsync(register, options, cancel)` registers the tokens for Dataverse, adds the web roles named by
`Rule.Roles`, and starts one site `customers`.

| Member of the host | Meaning |
| --- | --- |
| `Dataverse` | Tables, rows, contacts, faults and received requests. `Contact(name, role)` adds a contact who can sign in |
| `Site`, `Portal` | Web roles and table permissions, and the portal that signs the tokens |
| `PageClient(contactId)` | A page of a contact, or of a visitor without an ID |
| `AssertNotStored(text)` | Fails when the text is in any table, whatever its case. Bytes are read as UTF-8. The message names tables and columns |
| `Url`, `Services`, `Logs`, `ConnectionString` | The running host and its database, which goes with it |
| `StartAnotherAsync()` | Another instance of the application on the same database. It ends with the first one, or when you dispose it |
| `LoseWorkerAsync(jobId)` | The instance that runs the job loses it, as when its process dies. Another instance takes it at once, or the same one when there is no other |
| `LoseWorkerAfter(step)` | The same for the next job that finishes a step with this name, right after its result is stored. It happens once |

| Option | Meaning |
| --- | --- |
| `Prepare` | Adds tables, permissions and people before the start |
| `Settings`, `Services`, `Map` | Added after those of the test host, so they win |
| `Postgres` | Connection string, folder with programs or image. The default is `PORTAQOR_TESTING_POSTGRES`, then installed programs, then Docker |
| `UseDatabaseTemplate` | Copy the migrated template by default. Set to `false` to run every migration in each new test database |
| `ClearAccessOnChange` | Clear permissions on each change by default. Set to `false` to test production cache expiry |
| `DataverseRequests`, `PortalRequests` | `Include` selects requests to retain. `Limit` keeps the most recent matches. Defaults keep all, zero keeps none |
| `MinimumLogLevel`, `LogLimit` | Keep all host logs from `Information` by default. Set `None` or a zero limit to disable them |
| `StartupTimeout`, `EventTimeout` | Wait for application startup and for each live event, respectively. Both default to 30 seconds |
| `DataModel` | Storage for roles and permissions. Defaults to `Standard` unless enhanced authorization is enabled |
| `EnhancedAuthorization` | Use mapped users and generated privileges. Off by default, including with enhanced storage. Enabling it requires `DataModel.Enhanced` and selects it when omitted |

| Member of the page | Meaning |
| --- | --- |
| `CallAsync<T>(operation, input)` | The result of an operation. Add a `PageFile` when it accepts one |
| `DownloadAsync(operation, input)` | The `PageFile` that an operation returns |
| `StartJobAsync(job, input)` | Starts a job, also with a `PageFile`. The job has `ReadAsync`, `WaitAsync(state)`, `ResultAsync<T>`, `SendAsync(input, value)`, `CancelAsync` and `FollowAsync` |
| `FollowAsync(scope, key)` | A stream. `IsRefused` tells whether the contact may follow, `NextAsync(name)` returns the next [event](#live-updates), and `SetPresenceAsync(details)` does what [`setPresence`](guides/presence.md#show-who-does-what) does |

Each request has a new token and counts against the [limits](#configuration), except `WaitAsync`, which reads the database. A refusal
throws `PageException` with `Status`, `Code` and the whole `Problem`. A job that ends in another state than the expected one, and an event
that doesn't come within `EventTimeout`, throw `PortaqorTestException`.

### Engine double

`EngineDouble(register, options)` of the same package runs registered handlers in memory, with the rules of the engine for steps, waits,
shared state, live messages and jobs. Access rules, declared columns, time limits and the size of files are not checked.

| Member of the engine | Meaning |
| --- | --- |
| `CallAsync<T>(operation, input, call)` | Runs the handler of an operation. Its exception arrives as it is |
| `StartJob(job, input, call)` | A job as a page starts it. It runs only with `RunAsync` |
| `Now`, `Advance(time)` | The clock, also for handlers that ask a `TimeProvider`. Short pauses of `StartOnceAsync` and `PollAsync` move it too |
| `Jobs`, `Messages`, `Webhooks`, `State<T>(name, key)` | What is stored. Nothing of an operation or step that failed or still runs |
| `SetState(name, key, entry, value, owner)`, `SetViewers(scope, key, contacts)` | Shared state and presence that the handlers find. With `PresentContact<T>` also since when a contact is there, details and the simulated web roles filtered by `ViewerRoles` |
| `SetContact(id, columns)` | What `Contacts.DescribeAsync` says about a contact. Pass `active: false` for an inactive one. Any other one does not exist |

| Member of the job | Meaning |
| --- | --- |
| `RunAsync()` | One run from the top, until it ends, waits or fails. Returns the state, and throws only when the job can't run now, also when other work has its lock |
| `Answer(input, value, from)`, `Cancel()` | As from a page |
| `CanCancel` | `can.cancel` for somebody whom the rule lets cancel |
| `LoseWorkerAfter(step)` | Ends the run right after the step is stored, once. It counts as a failure |
| `State`, `Attempt`, `Failures`, `WaitsFor`, `WaitsUntil` | Where it is |
| `Result<T>()`, `Code`, `Reason`, `Error`, `ItemFailures`, `Progress`, `Steps`, `StepResult<T>(name)` | What came out |
| `EndWork` | The job that runs `OnEnded` and tells the starter. Null when nothing is registered |

`CallDouble` has the originator, web roles, information and file of a call, and the `Record`, `List`, `NewRecords` and `Application` that
its handler uses. `RecordDouble` is a row in memory. `EngineDoubleOptions` has `Services`, `Settings` and `Service`, which answers the
requests to a named service.

An operation that waits for a lock with `WhenBusy.Queue` moves the clock by half of its time limit, and then tries once more.

A step returns what its stored JSON says already in the run that makes it. In the engine only later runs do that.

## Large answers

Responses stay in memory until the client reads them. These limits also apply to endpoints you add to the
host. Give each instance at least 1 GiB of memory.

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
