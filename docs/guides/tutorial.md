# Build your first service

You build a service on a simulated portal: a list and an update of cases, an access rule of your own, a job, a webhook and a
page that follows changes. You need no Microsoft account. For a real site, see [Set it up from zero](installation.md).

The commands are for a POSIX shell; on Windows use Git Bash.

## 1. Get the tools

Install the [.NET SDK 11](https://dotnet.microsoft.com/download), Git, [Docker](https://docs.docker.com/get-started/get-docker/)
and [Node.js](https://nodejs.org) 26.13.1 or later in the 26.x line.

Below, `<portaqor>` is your copy of the repository. Build the packages into an empty folder of your own:

```bash
mkdir workshop && cd workshop
export WORK=$PWD
export VERSION=1.1.0-rc.2-dev.g$(git -C <portaqor> rev-parse --short HEAD)
dotnet pack <portaqor>/src/Portaqor/Portaqor.csproj -c Release -o "$WORK/packages" -p:Version=$VERSION
dotnet pack <portaqor>/src/Portaqor.Admin/Portaqor.Admin.csproj -c Release -o "$WORK/packages" -p:Version=$VERSION
```

Get the simulator, [Paqvilo Mirage](https://github.com/maksii/paqvilo):

```bash
git clone -c core.longpaths=true --branch 1.0.0 https://github.com/maksii/paqvilo "$WORK/paqvilo"
git -C "$WORK/paqvilo" checkout 8f178231149f92b64f9d4d53ec61e74dfda6bc56
(cd "$WORK/paqvilo" && npm ci --omit=dev --ignore-scripts --force)
```

## 2. Start the simulator

In a terminal of its own, start PostgreSQL and the simulator, and leave them running. `<workshop>` is the folder of step 1:

```bash
docker run -d --name pq-postgres -p 127.0.0.1:5432:5432 -e POSTGRES_HOST_AUTH_METHOD=trust postgres:18-alpine
node <portaqor>/samples/environment/mirage/start.mjs --paqvilo <workshop>/paqvilo/bin/paqvilo.mjs
```

It is ready at the line `{"ready":true,...}`. You use these names ([more](paqvilo.md#people)). Always use `127.0.0.1`, not
`localhost`.

| Name | What for |
| --- | --- |
| Portal `customers`, at `http://127.0.0.1:8101` | The portal of this tutorial |
| `ada` | A case manager. The portal gives her the cases of her account |
| `petra` | A partner. The portal gives her no case, but the table `smp_access` makes her administrator of a group |
| Dataverse at `http://127.0.0.1:8110` | Where the cases are |

## 3. An operation

Make a web application with the two packages:

```bash
cd "$WORK"
dotnet new nugetconfig
dotnet nuget add source packages --name workshop --configfile nuget.config
dotnet new web -o ServiceDesk
cd ServiceDesk
dotnet add package Portaqor --version $VERSION
dotnet add package Azure.Identity
```

Replace `Program.cs`. The simulator answers in place of Azure:

<!-- example: file Program.cs -->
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

Add `CaseModule.cs` with two operations and a scope that pages can follow. `Rule.Baseline()` allows what the web roles and
table permissions of the portal allow.

<!-- example: file CaseModule.cs -->
```csharp
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Portaqor;

public sealed class CaseModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        p.Operation<CaseQuery, Page<CaseItem>>("case.list")
            .OnList("smp_case")
            .Allow(Rule.Baseline())
            .Reads("smp_number", "smp_title")
            .ReadOnly()
            .Handle(async (context, input, cancel) =>
            {
                var query = FetchQuery.From("smp_case").Select("smp_number", "smp_title").OrderBy("smp_number");
                var page = await context.List.QueryAsync<CaseRow>(query, new PageRequest(input.Next, 25), cancel);
                return new Page<CaseItem>([.. page.Items.Select(row => new CaseItem(row.Id, row.Number, row.Title))], page.NextToken);
            });

        p.Operation<UpdateCase, None>("case.update")
            .OnRecord("smp_case", input => input.CaseId, Privilege.Write)
            .Allow(Rule.Baseline())
            .Writes("smp_title")
            .Handle(async (context, input, cancel) =>
            {
                await context.Record.UpdateAsync(new { Smp_Title = input.Title }, cancel);
                await context.Live.ChangedAsync("case", input.CaseId, cancel);
                return None.Value;
            });

        p.Scope("case").OnRecord("smp_case").Allow(Rule.Baseline());
    }
}

public sealed record CaseQuery(string? Next = null);

public sealed record UpdateCase(Guid CaseId, [StringLength(200, MinimumLength = 1)] string Title);

public sealed record CaseItem(Guid Id, string Number, string Title);

public sealed record CaseRow(
    [property: JsonPropertyName("smp_caseid")] Guid Id,
    [property: JsonPropertyName("smp_number")] string Number,
    [property: JsonPropertyName("smp_title")] string Title);
```

Replace `appsettings.json` with the settings of the simulator:

<!-- example: settings appsettings -->
```json
{
  "Portaqor": {
    "Dataverse": { "Url": "http://127.0.0.1:8110" },
    "Site": {
      "Name": "customers",
      "WebsiteId": "c1000000-0000-4000-8000-000000000001",
      "PermissionModel": "Standard",
      "Issuer": "127.0.0.1:8101",
      "Origin": "http://127.0.0.1:8101",
      "ClientId": "portaqor",
      "PublicKeys": [ "keys/customers.pem" ]
    },
    "Proxy": { "None": true }
  },
  "Identities": {
    "Pages": "a9900000-0000-4000-8000-000000000001",
    "Jobs": "a9900000-0000-4000-8000-000000000002"
  },
  "ConnectionStrings": { "Portaqor": "Host=127.0.0.1;Database=postgres;Username=postgres" }
}
```

Write the public keys of the portals, which check their tokens:

```bash
node <portaqor>/samples/environment/tools.mjs keys keys
```

Create the database and start the service:

```bash
export DOTNET_ENVIRONMENT=Development
export ASPNETCORE_URLS=http://127.0.0.1:8100
export AZURE_POD_IDENTITY_AUTHORITY_HOST=http://127.0.0.1:8110
dotnet run --no-launch-profile -- upgrade
dotnet run --no-launch-profile
```

At `Now listening on`, call it from a second terminal. These functions stand in for a page and its
[client](../../src/client/README.md):

```bash
token() { curl -s -X POST http://127.0.0.1:8105/token -H 'X-Sample: 1' -d "[\"$1\",\"customers\"]" | tr -d '"'; }
call() {  # call <address> <who> <JSON> [extra headers]
  curl -s "http://127.0.0.1:8100/v1/customers/$1" -H "Authorization: Bearer $(token "$2")" \
    -H 'Origin: http://127.0.0.1:8101' -H 'Portaqor-Client: 1.0.0' -H 'Content-Type: application/json' "${@:4}" -d "$3"
  echo
}
call operations/case.list ada '{}'
```

You see the cases C-1001, C-1002 and C-1007. `petra` gets an empty list:

```bash
call operations/case.list petra '{}'
```

Change the title of the first case, with its `id`. A change needs an `Idempotency-Key` of 16 to 128 letters, digits, `-` or
`_`, new for each new change:

```bash
CASE=<the id of C-1001>
call operations/case.update ada "{\"caseId\":\"$CASE\",\"title\":\"Pump leaks\"}" -H 'Idempotency-Key: tutorial-update-0001'
```

The answer is `{}`. When `petra` tries the same, it is `denied`.

## 4. An access path

`petra` manages a group of companies, which your tables say and no table permission does. An access path leads from the
contact over the access table and its accounts to the cases. Add `DeskModule.cs`:

<!-- example: file DeskModule.cs -->
```csharp
using Portaqor;

public sealed class DeskModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p) => p.Operation<CaseQuery, Page<CaseItem>>("desk.list")
        .OnList("smp_case")
        .Allow(Rule.Path("branch"))
        .Reads("smp_number", "smp_title")
        .ReadOnly()
        .Handle(async (context, input, cancel) =>
        {
            var query = FetchQuery.From("smp_case").Select("smp_number", "smp_title").OrderBy("smp_number");
            var page = await context.List.QueryAsync<CaseRow>(query, new PageRequest(input.Next, 25), cancel);
            return new Page<CaseItem>([.. page.Items.Select(row => new CaseItem(row.Id, row.Number, row.Title))], page.NextToken);
        });
}
```

Register it in `Program.cs`, inside `AddPortaqor`:

<!-- example: in-program -->
```csharp
    p.Add<DeskModule>();
```

Add the path inside `Portaqor` in `appsettings.json`. The roles 192350001 and 192350002 are "Branch manager" and "Admin":

<!-- example: settings appsettings -->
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
              "smp_role in [192350001, 192350002]",
              "smp_validfrom <= now",
              "smp_validuntil is null or smp_validuntil > now"
            ]
          },
          { "To": "account", "Via": "smp_scopeaccountid", "IncludeDescendants": true },
          { "To": "smp_case", "Via": "smp_accountid" }
        ],
        "Allows": [ "read" ]
      }
    }
  }
}
```

Restart the service with `dotnet run --no-launch-profile`, then:

```bash
call operations/desk.list petra '{}'
```

`petra` now sees the cases of her group and the accounts below. In `Development` the service says why:

```bash
call explain/desk.list petra '{}'
```

To combine both rules, use `Rule.Any(Rule.Baseline(), Rule.Path("branch"))`.

## 5. A job

A [job](jobs.md) does work that goes on without the page, at least once. Add `ReportModule.cs`:

<!-- example: file ReportModule.cs -->
```csharp
using System.Text.Json.Serialization;
using Portaqor;

public sealed class ReportModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p) => p.Job<None, CaseReport>("case.report")
        .OnList("smp_case")
        .Allow(Rule.Baseline())
        .Reads("smp_number")
        .StartableByPages()
        .Handle(async (context, _, cancel) =>
        {
            var count = await context.StepAsync("count", async (_, stop) =>
            {
                var cases = 0;
                var query = FetchQuery.From("smp_case").Select("smp_number");
                await foreach (var row in context.List.QueryAllAsync<NumberRow>(query, stop)) cases++;
                return cases;
            }, cancel);
            await context.ReportAsync(new JobProgress(100, $"{count} cases counted"), cancel);
            return new CaseReport(count);
        });
}

public sealed record CaseReport(int Cases);

public sealed record NumberRow([property: JsonPropertyName("smp_number")] string Number);
```

<!-- example: in-program -->
```csharp
    p.Add<ReportModule>();
```

Restart the service, start the job and read its state:

```bash
call jobs/case.report ada '{}' -H 'Idempotency-Key: tutorial-report-0001'
JOB=<the id>
curl -s "http://127.0.0.1:8100/v1/customers/jobs/$JOB" -H "Authorization: Bearer $(token ada)" \
  -H 'Origin: http://127.0.0.1:8101' -H 'Portaqor-Client: 1.0.0'
```

The `state` is `succeeded` and the `result` is `{"cases":3}`. A handler can run again after a failure, so put each effect into
a step.

## 6. A webhook and a message

Staff change cases in Dataverse. A webhook tells your service, which tells open pages. Add `ChangesModule.cs`:

<!-- example: file ChangesModule.cs -->
```csharp
using Portaqor;

public sealed class ChangesModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        p.Message<Notice>("notice", "case");

        p.Caller("dataverse", CallerSignIn.ApiKey("x-portaqor-key"))
            .DataverseEvent("case-changed")
            .Handle(async (context, change, cancel) =>
            {
                await context.Live.ChangedAsync("case", change.Row.Id, cancel);
                await context.Live.SendAsync("case", change.Row.Id, new Notice("Staff changed this case."), cancel);
            });
    }
}

public sealed record Notice(string Text);
```

<!-- example: in-program -->
```csharp
    p.Add<ChangesModule>();
```

Add the hash of the key that Dataverse sends, inside `Portaqor` (`printf %s <key> | openssl dgst -sha256` makes it):

<!-- example: settings appsettings -->
```json
{
  "Portaqor": {
    "Callers": {
      "dataverse": { "KeyHashes": [ "sha256:1f2f93d0698cbd1a1d14ba79a8fa1e814cb8debf60e20da0284290c977787e94" ] }
    }
  }
}
```

Restart the service and register the webhook for Create, Update and Delete of a case. In a real environment, register it
with the Plug-in Registration Tool as **asynchronous**.

```bash
node <portaqor>/samples/environment/tools.mjs webhook http://127.0.0.1:8100/v1/hooks/dataverse/case-changed smp_case
```

Follow the case in a third terminal, after you define `token` and `CASE` there:

```bash
curl -N "http://127.0.0.1:8100/v1/customers/events" -H "Authorization: Bearer $(token ada)" \
  -H 'Origin: http://127.0.0.1:8101' -H 'Portaqor-Client: 1.0.0' -H 'Content-Type: application/json' \
  -d "{\"scopes\":[{\"name\":\"case\",\"key\":\"$CASE\"}]}"
```

At `event: ready`, change the case as a user of Dataverse would:

```bash
ACCESS=$(curl -s "http://127.0.0.1:8110/metadata/identity/oauth2/token?api-version=2018-02-01&resource=http://127.0.0.1:8110&client_id=a9900000-0000-4000-8000-000000000005" \
  -H 'Metadata: true' | grep -o '"access_token":"[^"]*' | cut -d'"' -f4)
curl -s -X PATCH "http://127.0.0.1:8110/api/data/v9.2/smp_cases($CASE)" -H "Authorization: Bearer $ACCESS" \
  -H 'Content-Type: application/json' -d '{"smp_title":"Changed by staff"}'
```

Within seconds the stream shows `event: changed` and `event: message`. Changes that your own service makes are not announced
twice.

## 7. A page in the portal

A page uses the [browser client](../../src/client/README.md). Save this as `page.html` in the folder of step 1:

<!-- example: none -->
```html
<!doctype html>
<meta charset="utf-8">
<title>My cases</title>
<h1>My cases</h1>
<p id="message" role="status">Reading…</p>
<p id="sign-in" hidden><a href="/SignIn?returnUrl=/my-page">Sign in</a> to see your cases.</p>
<ul id="cases"></ul>
<script type="module">
  import { createClient } from '/portaqor-client.js';

  const portaqor = createClient({ url: 'http://127.0.0.1:8100', site: 'customers', clientId: 'portaqor' });
  const element = id => document.getElementById(id);

  let reads = 0;

  async function read() {
    const mine = ++reads;
    const { items } = await portaqor.run('case.list');
    // Changes can come faster than answers: an older list must not replace a newer one.
    if (mine !== reads) return items;
    element('cases').replaceChildren(...items.map(item => {
      const row = document.createElement('li');
      // Always textContent: the text comes from data.
      row.textContent = `${item.number} ${item.title}`;
      return row;
    }));
    element('message').textContent = '';
    return items;
  }

  try {
    const items = await read();
    // A page can follow 50 topics, and there is nothing to follow without cases.
    const scopes = items.slice(0, 50).map(item => ({ name: 'case', key: item.id }));
    // onReady reads once more: a change made before the stream was there is not announced.
    if (scopes.length) portaqor.follow({ scopes }, { onReady: read, onChanged: read, onReset: read });
  } catch (error) {
    if (error.code === 'sign_in') {
      element('message').textContent = '';
      element('sign-in').hidden = false;
    } else {
      element('message').textContent = `This did not work (${error.code}). Reference: ${error.reference ?? 'none'}`;
    }
  }
</script>
```

Build the client, stop the simulator with Ctrl+C and start it again with your page:

```bash
(cd <portaqor>/src/client && npm ci && npm run build)
node <portaqor>/samples/environment/mirage/start.mjs --paqvilo <workshop>/paqvilo/bin/paqvilo.mjs --page <workshop>/page.html
```

The simulator reads the page at its start. Restart the service too, or every call is 503 `unavailable`. Open
`http://127.0.0.1:8101/my-page` and sign in as `ada`. Change a title with `call operations/case.update`: the open page shows
it.

On a real site the page is a web page, the client a web file and `url` the address of your service.

## When something fails

| What you see | Why, and what to do |
| --- | --- |
| The start lists problems | Each line names a setting or registration |
| 401 `sign_in` | The token is older than 15 minutes, or the work folder of the simulator was removed: write the keys again and restart the service |
| 403 `denied` | The rule says no, or the row does not exist. In `Development`, call `explain/` in place of `operations/` |
| 400 `invalid` | The answer names the field. A change also needs the `Idempotency-Key` |
| `key_reused` | Use a new key for another change |
| 503 `unavailable` | PostgreSQL or Dataverse does not answer. After a new start of the simulator, restart the service |
| `failed` | An error in your handler. The log has the reference number |

See [Troubleshooting](troubleshooting.md) for more. To finish, stop both programs and run `docker rm -f pq-postgres`.

Next: [Permissions](permissions.md), [Set it up from zero](installation.md) and the [reference](../contracts.md).
