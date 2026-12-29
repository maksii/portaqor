# Test your application

The package [Portaqor.Testing](https://www.nuget.org/packages/Portaqor.Testing) runs your registrations in the real host, in
the process of your test. It brings a fake Dataverse, a fake portal that signs the tokens and a PostgreSQL database for
each host. You need no portal, Microsoft account or simulator.

To try your pages in a browser, use [Paqvilo](paqvilo.md) instead.

## Install

In your .NET 11 test project, add the package in the same version as `Portaqor`. It works with any test framework.

```bash
dotnet add package Portaqor.Testing
```

PostgreSQL 16 or later comes from the first of these that exists:

1. `PortaqorTestOptions.Postgres`, or the environment variable `PORTAQOR_TESTING_POSTGRES`. Set a connection string of a
   server where the user may create databases, a folder with the programs of PostgreSQL, or an image name for Docker.
2. Installed programs, found in `PATH` and the usual folders. This works without Docker, but not as root.
3. Docker, with `postgres:18-alpine`.

A relative folder starts at the current working directory. For example, set `PORTAQOR_TESTING_POSTGRES=./postgres/bin`
to use a local installation. To exercise the container even with PostgreSQL installed, set it to `postgres:18-alpine`.

A temporary server starts once per source and test process. It ends with the process. On Windows, if you kill the process
forcibly, the next start with the same PostgreSQL installation removes the remaining server.
On your own server, the tests remove the databases that they created. A killed test process can leave some there, with names that start
with `portaqor_test_`.

If nothing is found, the exception lists what was tried.

## Write a test

Add your tables before the start, because the host checks that the tables and columns of the registrations exist. Web roles
named in `Rule.Roles` are added to the site for you. Add rows, contacts and permissions at any time.

```csharp
using Portaqor;
using Portaqor.Testing;

public static class OrderTests
{
    public static async Task RenameAndCopyAsync(CancellationToken cancel)
    {
        await using var env = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), new PortaqorTestOptions
        {
            Prepare = (dataverse, site) => dataverse.Table("smp_Order", table => table.Text("smp_Note"), name: "smp_Name"),
        }, cancel);
        var ada = env.Dataverse.Contact("Ada Example", role: "Order Manager");
        var order = env.Dataverse.Add("smp_order", new { smp_name = "Pump" });
        var page = env.PageClient(ada);

        // A live scope and an operation.
        await using var live = await page.FollowAsync("orders", "all", cancel);
        await page.CallAsync<None>("order.rename", new RenameOrder(order, "Valve"), cancel);
        await live.NextAsync("changed", cancel);

        // A job that waits for an answer.
        var job = await page.StartJobAsync("order.copy", new CopyOrder(order), cancel);
        await job.WaitAsync(JobState.Waiting, cancel);
        await job.SendAsync("approval", new Approval(true), cancel);
        var copy = await job.ResultAsync<OrderCopy>(cancel);
        if (copy.Name != "Valve") throw new InvalidOperationException("The copy has another name.");

        // Nothing about the person is in PostgreSQL.
        env.AssertNotStored("Ada Example");
    }

    public static async Task RefuseOthersAsync(PortaqorTestHost env, Guid order, CancellationToken cancel)
    {
        var bob = env.Dataverse.Contact("Bob Sample");
        try
        {
            await env.PageClient(bob).CallAsync<None>("order.rename", new RenameOrder(order, "Mine"), cancel);
        }
        catch (PageException refused) when (refused.Code == "denied")
        {
            return;
        }

        throw new InvalidOperationException("Bob has no role and renamed the order.");
    }
}

public sealed class OrderModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        p.Operation<RenameOrder, None>("order.rename")
            .OnRecord("smp_order", input => input.OrderId, Privilege.Write).Allow(Rule.Roles("Order Manager")).Writes("smp_name")
            .Handle(async (context, input, cancel) =>
            {
                await context.Record.UpdateAsync(new { smp_name = input.Name }, cancel);
                await context.Live.ChangedAsync("orders", "all", cancel);
                return None.Value;
            });

        p.Job<CopyOrder, OrderCopy>("order.copy")
            .OnRecord("smp_order", input => input.OrderId, Privilege.Read).Allow(Rule.Roles("Order Manager")).Reads("smp_name")
            .Input<Approval>("approval").StartableByPages()
            .Handle(async (context, input, cancel) =>
            {
                var order = await context.StepAsync("read", (_, token) => context.Record.ReadAsync<OrderCopy>(token), cancel);
                await context.WaitForAsync<Approval>("approval", TimeSpan.FromHours(1), cancel);
                return order;
            });

        p.Scope("orders").WithoutRecord("One list for everybody.").Allow(Rule.Roles("Order Manager"));
    }
}

public sealed record RenameOrder(Guid OrderId, string Name);

public sealed record CopyOrder(Guid OrderId);

public sealed record Approval(bool Granted);

public sealed record OrderCopy([property: System.Text.Json.Serialization.JsonPropertyName("smp_name")] string Name);
```

## Test table permissions

For `Rule.Baseline()`, give the site the table permissions that your portal has.

<!-- example: none -->
```csharp
Prepare = (dataverse, site) =>
{
    dataverse.Table("smp_Order", table => table.Lookup("smp_ContactId", "contact", "smp_contact_smp_order"), name: "smp_Name");
    site.Permission("Own orders", "smp_order", Scope.Contact, Rights.Read | Rights.Write, [site.Role("Customer")], "smp_contact_smp_order");
}
```

The simulated portal inherits [web roles on child permissions](permissions.md#web-roles-on-child-permissions).
To test a stricter host alongside it, include `Portaqor:Sites:customers:RequireChildPermissionRoles` with
the value `"true"` in the dictionary you pass to `PortaqorTestOptions.Settings`.

A change of roles, permissions or people counts at once in the test host by default. Set
`PortaqorTestOptions.ClearAccessOnChange` to `false` to test with production cache expiry.
Set `UseDatabaseTemplate` to `false` to run migrations from scratch. Both modes use a private database
that is removed with the host. `StartAnotherAsync` shares that database.

Choose storage and authorization separately.

- `new PortaqorTestOptions { DataModel = DataModel.Enhanced }` stores roles in `powerpagecomponent`.
  `Rule.Baseline()` still checks standard table permissions.
- `new PortaqorTestOptions { EnhancedAuthorization = true }` selects enhanced storage, turns on
  enhanced authorization and gives the application users the privileges to act for contacts.
  `Rule.MayCreate` also requires the contact to be able to read the new row. Explicitly selecting
  `DataModel.Standard` with enhanced authorization is an error.

`env.Dataverse.Contact(...)` creates a mapped user for each site with enhanced authorization.
To test a missing or disabled mapping, create a contact with `env.Dataverse.Add("contact", ...)`
and add only the mappings you want with `env.Site.MapUser(...)`.

## Choose what the fakes keep

The fakes retain requests for inspection. Keep only the ones you need, especially when testing private payloads.
For example, these host options keep at most 20 reads of orders, no portal requests and no host logs.

<!-- example: none -->
```csharp
var options = new PortaqorTestOptions
{
    DataverseRequests = new() { Limit = 20, Include = request => request.Method == "GET" && request.Table == "smp_order" },
    PortalRequests = new() { Limit = 0 },
    MinimumLogLevel = Microsoft.Extensions.Logging.LogLevel.None,
};
```

Set `Capture` on `env.Dataverse.Requests`, `FakePortal` or `FakeService` to change retention while running.
Lowering the limit also trims the log. A new filter applies to future requests. To forget older requests,
call `env.Dataverse.Requests.Clear()` or `ClearRequests()` on the portal or service. A batch includes its
entire body, so exclude the whole batch when any part is private.

Filtering affects only the request log. The fake still processes the request, runs scripted faults and
counts arrivals in `CountDuringAsync`. The number in the log can therefore have gaps. Service token
requests are always excluded. To limit host logs separately, set `LogLimit` to the number of recent entries to keep per instance.

## Lose a worker

A job goes on elsewhere when its process dies, and finished steps don't run again. To test that your handler can take it,
start a second instance and take the job away right after a step. You don't wait for the lease to end.

```csharp
using Portaqor.Testing;

public static class LostWorkerTests
{
    public static async Task FinishElsewhereAsync(PortaqorTestHost env, Guid contact, Guid order, CancellationToken cancel)
    {
        await using var other = await env.StartAnotherAsync(cancel);
        env.LoseWorkerAfter("read");

        var job = await env.PageClient(contact).StartJobAsync("order.copy", new CopyOrder(order), cancel);
        await job.WaitAsync(JobState.Waiting, cancel);
    }
}
```

`env.LoseWorkerAsync(job.Id, cancel)` takes a job away in the middle of whatever it does. A lost worker counts as one failed
attempt, as in production. To test successive losses, call `LoseWorkerAfter` for several different steps before
starting the job. Allow enough attempts for each loss and a final run.

Instances started with the same portal key share its public certificate. If you call `env.Portal.Rotate()`,
new instances use the new certificate. The files used by running instances stay unchanged.

## Unit-test a handler

Services registered with the double can inject `IConfiguration`. It includes the built-in test settings and
`EngineDoubleOptions.Settings`. A configuration registered by your module or through
`EngineDoubleOptions.Services` takes precedence for injection.

`EngineDouble` runs your registered handlers in memory, without a host, PostgreSQL or Dataverse. It follows the rules of
the engine: a step result has to survive JSON, a step name counts once, a wait ends the run, and the next run starts at the top.
The double commits pending changes together. For example, if a job already has 99 unread answers and a handler
sends two more in one operation, the limit of 100 rejects both answers and discards any pending state changes and messages.
As in the host, `TrySetAsync` and `UpdateAsync` take effect immediately and survive a later failure.

```csharp
using Portaqor.Testing;

public static class OrderCopyTests
{
    public static async Task CopyOnceAsync(CancellationToken cancel)
    {
        await using var engine = new EngineDouble(p => p.Add<OrderModule>());
        var order = new RecordDouble("smp_order", Guid.NewGuid(), new Dictionary<string, object?> { ["smp_name"] = "Valve" });
        var job = engine.StartJob("order.copy", new CopyOrder(order.Id), new CallDouble { Record = order });

        // Each call is one run of the handler. This one loses its worker after the step.
        job.LoseWorkerAfter("read");
        await job.RunAsync(cancel);
        if (await job.RunAsync(cancel) != JobState.Waiting) throw new InvalidOperationException("The job waits for its approval.", job.Error);

        job.Answer("approval", new Approval(true));
        await job.RunAsync(cancel);
        if (job.Result<OrderCopy>()?.Name != "Valve") throw new InvalidOperationException("The copy has another name.");
    }
}
```

- The clock stands still. `engine.Advance(time)` ends delays, deadlines and shared state.
- `engine.Messages`, `Jobs`, `Webhooks` and `State<T>(name, key)` show what the handlers stored.
- [`Exclusive`](../contracts.md#work-that-must-not-overlap) works as in the engine: other work gets `busy`, and a queued job can't run until the lock is
  free. The exception of `RunAsync` names who has it.
- After [`DisallowCancelAsync`](../contracts.md#when-it-is-too-late-to-cancel), `job.CanCancel` is false and `job.Cancel()` is refused with `too_late`. With
  the test host, ask `CanCancelAsync` of the job.
- `RunAsync` doesn't throw what the handler threw. Look at `job.Error`, or call `job.Result<T>()`, which throws with it.
- `engine.SetViewers` and `engine.SetContact` say who has a scope open and what the contacts are called.
- `engine.SetConversationAuthors("order", "a", id, authors)` supplies an active room's viewer references mapped to
  contact IDs. Pass `site` for a site other than `customers`. Enable `ResolveAuthors` to read them with
  `context.Live.Conversations.AuthorsAsync`. Enable `AllowServerEnd` separately to call `EndAsync`.
  Each committed call appears in `engine.ConversationEnds` and clears the matching map. A null ID clears all
  rooms on that site, scope and key. Use the test host for opening, expiry, presence changes and lifecycle callbacks.
- To test an evaluator directly, check `AccessAnswer.Kind`, `RecordIds` and `Reason`. For code that takes a row,
  use `Row.Create(table, id, values)`. Include every column the code reads, with `null` for an empty column.
- No rule is asked and no declared column is checked. Test those with the test host.

## Test failures

- `env.Dataverse.Faults` makes Dataverse slow, throttled or silent for the next requests, or for those of one table.
- `env.Dataverse.Requests` has the requests that your code sent. `Operations`, `Writes` and `For(table)` list individual
  operations in order, including the parts of a batch. Await `request.Finished` before checking the final status.
  `Take()` returns the HTTP requests and clears the log in one call.
- `FakeService` stands in for another system. Put its `Url` into `PortaqorTestOptions.Settings` as the address of your named
  service.
- `env.Portal.HostileTokens(...)` gives tokens that the host must refuse.
- `env.Logs` has what the host logged.

The [reference](../contracts.md#test-host) lists all members.
