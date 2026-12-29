# Build your first service

Build a small .NET backend for a simulated Power Pages site. First, list and update cases as two contacts with
different permissions. Then add a job, a Dataverse webhook and a page that refreshes after each edit.

You don't need a Microsoft account. To use a real site, [connect Power Pages to your backend](installation.md).
This tutorial builds local packages from your checkout. For an existing application, see
[installing from NuGet.org and npm](installation.md#install-from-nugetorg-and-npm).

## 1. Get the tools

Install the [.NET SDK 11](https://dotnet.microsoft.com/download), Git, [Docker](https://docs.docker.com/get-started/get-docker/)
and [Node.js](https://nodejs.org) 26.13.1 or later in the 26.x line.

To get a fresh checkout, run `git clone https://github.com/maksii/portaqor`. This gets the default branch.
If you're following a tag or another branch, check out that revision in `portaqor` first. Use the commands in
`docs/guides/tutorial.md` from the same checkout so the package versions match the code.

If you ran the [Docker sample](try.md#stop-the-sample), stop it first to free its ports. Open three Bash
terminals in the repository root (Git Bash on Windows). You'll use curl to test the API.

**Terminal 1 (backend).** Create an empty `workshop` folder next to the repository. Build the local packages and browser
client. Keep this terminal open for step 3 so that `WORK`, `REPO` and `VERSION` stay set.

```bash
export REPO="$(pwd -P)"
mkdir ../workshop && cd -P ../workshop &&
export WORK="$PWD" &&
export VERSION=1.1.2-dev.g$(git -C "$REPO" rev-parse --short HEAD) &&
dotnet pack "$REPO/src/Portaqor/Portaqor.csproj" -c Release -o "$WORK/packages" -p:Version=$VERSION &&
dotnet pack "$REPO/src/Portaqor.Admin/Portaqor.Admin.csproj" -c Release -o "$WORK/packages" -p:Version=$VERSION &&
(cd "$REPO/src/client" && npm ci && npm run build)
```

## 2. Start the simulator

**Terminal 2 (simulator).** Run these commands from the repository root to install and start [Paqvilo Mirage](paqvilo.md).
The disposable PostgreSQL container allows passwordless access on loopback. Use it only on a trusted development machine.

```bash
bash eng/install-paqvilo.sh
docker run -d --name pq-postgres -p 127.0.0.1:5432:5432 -e POSTGRES_HOST_AUTH_METHOD=trust postgres:18-alpine
node samples/environment/mirage/start.mjs --paqvilo .portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs
```

Wait for `{"ready":true,...}` and leave the simulator running. Use `127.0.0.1` throughout.
The [sample contacts](paqvilo.md#people) have different rights.

| Address or contact | Role in this example |
| --- | --- |
| Portal `customers`, at `http://127.0.0.1:8101` | The simulated Power Pages site |
| `ada` | Case manager with access to cases for her account |
| `petra` | Partner with a group grant in `smp_access` and no portal permission for cases |
| Dataverse at `http://127.0.0.1:8110` | Stores the sample cases |

For your own application later, [one command](paqvilo.md#start-everything-with-one-command) starts the database, the schema and the
application with the settings of the simulator.

## 3. An operation

**Terminal 1.** Create an ASP.NET Core project. Map Portaqor to the local packages and use NuGet.org for
Azure.Identity and the other dependencies.

```bash
cd "$WORK"
cat > nuget.config <<'EOF'
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="workshop" value="packages" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
    <packageSource key="workshop"><package pattern="Portaqor" /><package pattern="Portaqor.*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
dotnet new web -o ServiceDesk
cd ServiceDesk
dotnet add package Portaqor --version $VERSION
dotnet add package Azure.Identity
```

Replace `ServiceDesk/Program.cs`. The backend uses different identities for page requests and jobs.
The simulator supplies both tokens.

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
        var token = await identity.GetTokenAsync(new TokenRequestContext([request.Scope]), cancel);
        return new DataverseToken(token.Token, token.ExpiresOn);
    });
    p.Add<CaseModule>();
});

var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);
```

Add `CaseModule.cs` alongside `Program.cs`. Both operations use `Rule.Baseline()` to apply portal web roles and table
permissions. The `case` scope lets pages follow changes to individual cases.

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

Replace `appsettings.json` with the simulator settings.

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

Save the public keys so Portaqor can verify each site's tokens.

```bash
node "$REPO/samples/environment/tools.mjs" keys keys
```

Create the schema and start the service. Keep the identity settings below local to this terminal.

```bash
export DOTNET_ENVIRONMENT=Development
export ASPNETCORE_URLS=http://127.0.0.1:8100
export AZURE_POD_IDENTITY_AUTHORITY_HOST=http://127.0.0.1:8110
dotnet run --no-launch-profile -- upgrade
dotnet run --no-launch-profile
```

**Terminal 3 (requests).** Wait for `Now listening on` in terminal 1. Then run these commands from the repository root.
The simulator's `/token` helper signs in as a sample contact. On a real site the [browser client](implicit-grant.md)
gets the ID token from Power Pages.

```bash
token() { curl -s -X POST http://127.0.0.1:8105/token -H 'X-Sample: 1' -d "[\"$1\",\"customers\"]" | tr -d '"'; }
call() {  # call <address> <who> <JSON> [extra headers]
  curl -sS "http://127.0.0.1:8100/v1/customers/$1" -H "Authorization: Bearer $(token "$2")" \
    -H 'Origin: http://127.0.0.1:8101' -H 'Portaqor-Client: 1.0.0' -H 'Content-Type: application/json' "${@:4}" -d "$3"
  echo
}
call operations/case.list ada '{}'
```

Ada sees C-1001, C-1002 and C-1007. Make the same call as Petra and check that `items` is empty.

```bash
call operations/case.list petra '{}'
```

Change the title of the first case. Each new change needs its own `Idempotency-Key` of 16 to 128 letters, digits,
hyphens or underscores. Reuse a key only when retrying the same request.

```bash
CASE=$(call operations/case.list ada '{}' | node -p "JSON.parse(require('fs').readFileSync(0)).items[0].id")
call operations/case.update ada "{\"caseId\":\"$CASE\",\"title\":\"Pump leaks\"}" -H 'Idempotency-Key: tutorial-update-0001'
```

Ada's update succeeds. To check the write permission, try the same case as Petra. Expect `denied`.

```bash
call operations/case.update petra "{\"caseId\":\"$CASE\",\"title\":\"Mine\"}" -H 'Idempotency-Key: tutorial-update-0002'
```

## 4. An access path

Petra manages a group of companies. The portal has no table permission for this relationship, but `smp_access`
records her role on an account. Add `DeskModule.cs` to expose a second list that follows this relationship.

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

Register the module inside `AddPortaqor` in `Program.cs`, after `p.Add<CaseModule>();`.

<!-- example: in-program -->
```csharp
    p.Add<DeskModule>();
```

Merge `AccessPaths` into the existing `Portaqor` object in `appsettings.json`. The path starts at Petra's contact,
follows a current Branch manager (192350001) or Admin (192350002) grant, then includes child accounts and their cases.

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

In terminal 1, stop the service with Ctrl+C and run `dotnet run --no-launch-profile` again.
After each edit below, restart the same way. In terminal 3, request the new list.

```bash
call operations/desk.list petra '{}'
```

Petra should see C-1001 and C-1004, but not C-1006. In `Development`, ask Portaqor why.

```bash
call explain/desk.list petra '{}'
```

To combine both rules, use `Rule.Any(Rule.Baseline(), Rule.Path("branch"))`.

## 5. A job

Add `ReportModule.cs` to count the cases Ada can read. This [job](jobs.md) keeps running if Ada closes the page.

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

Register it inside `AddPortaqor` in `Program.cs`.

<!-- example: in-program -->
```csharp
    p.Add<ReportModule>();
```

Restart the service in terminal 1. In terminal 3, start the job and use the returned ID to read its state.

```bash
JOB=$(call jobs/case.report ada '{}' -H 'Idempotency-Key: tutorial-report-0001' | node -p "JSON.parse(require('fs').readFileSync(0)).id")
curl -s "http://127.0.0.1:8100/v1/customers/jobs/$JOB" -H "Authorization: Bearer $(token ada)" \
  -H 'Origin: http://127.0.0.1:8101' -H 'Portaqor-Client: 1.0.0'
```

If `state` is `queued` or `running`, repeat just the `curl` command. Expect `succeeded` and a `result` of `{"cases":3}`.
Jobs run at least once. Isolate each side effect in a named step and make it safe to retry.

## 6. A webhook and a message

When staff change a case directly in Dataverse, a webhook can notify your service. Add `ChangesModule.cs` to
forward a change event and a message to readers of the case.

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

Register it inside `AddPortaqor` in `Program.cs`.

<!-- example: in-program -->
```csharp
    p.Add<ChangesModule>();
```

Merge `Callers` into `Portaqor` in `appsettings.json`. This hash matches the simulator's test key.
For a real [Dataverse webhook](integrations.md#dataverse-webhooks), hash your own key with `printf %s "$KEY" | openssl dgst -sha256`.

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

Restart the service. In terminal 3, register the webhook for Create, Update and Delete of a case.
In a real environment, use the Plug-in Registration Tool and choose **asynchronous**.

```bash
node samples/environment/tools.mjs webhook http://127.0.0.1:8100/v1/hooks/dataverse/case-changed smp_case
```

Keep using terminal 3. Open the event stream in the background so you can send the next request from the same shell.

```bash
curl -sSN "http://127.0.0.1:8100/v1/customers/events" -H "Authorization: Bearer $(token ada)" \
  -H 'Origin: http://127.0.0.1:8101' -H 'Portaqor-Client: 1.0.0' -H 'Content-Type: application/json' \
  -d "{\"scopes\":[{\"name\":\"case\",\"key\":\"$CASE\"}]}" &
stream=$!
```

Wait for `event: ready`, then change the case as a Dataverse user.

```bash
ACCESS=$(curl -s "http://127.0.0.1:8110/metadata/identity/oauth2/token?api-version=2018-02-01&resource=http://127.0.0.1:8110&client_id=a9900000-0000-4000-8000-000000000005" \
  -H 'Metadata: true' | grep -o '"access_token":"[^"]*' | cut -d'"' -f4)
curl -s -X PATCH "http://127.0.0.1:8110/api/data/v9.2/smp_cases($CASE)" -H "Authorization: Bearer $ACCESS" \
  -H 'Content-Type: application/json' -d '{"smp_title":"Changed by staff"}'
```

Look for `event: changed` and `event: message`. Stop the background stream with `kill "$stream"`.
Changes that your own service makes are not announced twice.

## 7. A page in the portal

Save this as `workshop/page.html`, alongside the `ServiceDesk` folder. The [browser client](../../src/client/README.md)
reads the first page of cases and follows each of those records.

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

  function failed(error) {
    ++reads;
    element('cases').replaceChildren();
    if (error.code === 'sign_in') {
      element('message').textContent = '';
      element('sign-in').hidden = false;
    } else {
      element('message').textContent = `This did not work (${error.code}). Reference: ${error.reference ?? 'none'}`;
    }
  }

  portaqor.addEventListener('otheruser', () => location.reload());

  async function read() {
    const mine = ++reads;
    let result;
    try {
      result = await portaqor.run('case.list');
    } catch (error) {
      if (mine === reads) failed(error);
      return [];
    }
    // Changes can come faster than answers: an older list must not replace a newer one.
    if (mine !== reads) return [];
    const { items } = result;
    element('cases').replaceChildren(...items.map(item => {
      const row = document.createElement('li');
      // Always textContent: the text comes from data.
      row.textContent = `${item.number} ${item.title}`;
      return row;
    }));
    element('message').textContent = '';
    return items;
  }

  const items = await read();
  // A page can follow 50 topics, and there is nothing to follow without cases.
  const scopes = items.slice(0, 50).map(item => ({ name: 'case', key: item.id }));
  // onReady reads once more: a change made before the stream was there is not announced.
  if (scopes.length) portaqor.follow({ scopes }, {
    onReady: read, onChanged: read, onReset: read, onRefused: read, onEnd: failed,
  });
</script>
```

In terminal 2, stop the simulator with Ctrl+C and restart it with your page. It reads the HTML at startup.

```bash
node samples/environment/mirage/start.mjs --paqvilo .portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs --page ../workshop/page.html
```

When the simulator is ready, restart the backend in terminal 1 to avoid `503 unavailable`. Open
[My cases][local-page] at `http://127.0.0.1:8101/my-page` and sign in as `ada`.
In terminal 3, change the title again with a fresh key.

```bash
call operations/case.update ada "{\"caseId\":\"$CASE\",\"title\":\"Pump repaired\"}" -H 'Idempotency-Key: tutorial-update-0003'
```

Look for **Pump repaired** on the open page. On a real site, [upload the client as a web file](installation.md#10-the-client-and-a-page-on-the-portal)
and point `url` at your HTTPS backend.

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

See [Troubleshooting](troubleshooting.md) for more. To finish, stop the backend and simulator with Ctrl+C.
Run `docker rm -f -v pq-postgres` only when you're ready to delete the tutorial database and its anonymous volume.

[Explore permission rules](permissions.md), [connect Power Pages to your backend](installation.md) or
[browse the API reference](../contracts.md).

[local-page]: http://127.0.0.1:8101/my-page
