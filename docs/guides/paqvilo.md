# Local testing with Paqvilo

[Paqvilo Mirage](https://github.com/maksii/paqvilo) is a separate AGPL-3.0 program that simulates Power Pages portals and
Dataverse, so you can run and test your backend on your computer.

To test handlers and jobs in your own test project, use the [test host](testing.md), which needs no simulator.

The [sample environment](../../samples/environment/README.md) gives it four invented portals, two organizations, people,
rights and data.

## Get it

For the [complete sample](try.md), Docker Compose pulls the published Mirage image and builds the browser client.
To run the simulator separately, prepare the client from the Portaqor repository root in Bash (Git Bash on Windows).

```bash
(cd src/client && npm ci && npm run build)
```

Without Node.js, set `SAMPLE_CLIENT` to the folder containing `portaqor-client-<version>.js` from a release instead.

To run **Mirage outside Docker**, use Node.js 26.13.1 or later in the 26.x line. From the repository root,
install `paqvilo@1.0.0` from npm with the project's lockfile.

```bash
bash eng/install-paqvilo.sh
```

## Start

Run the following commands in `samples/environment`.

**In Docker.** Compose pulls the slim image for your platform by digest on first use.

```bash
docker compose -f compose.mirage.yml up -d --wait     # a few seconds, then everything answers
docker compose -f compose.mirage.yml logs -f mirage   # what it writes
docker compose -f compose.mirage.yml down -v          # stop, and forget the data and keys
```

**Without Docker.** Stop Mirage with Ctrl+C.

```bash
node mirage/start.mjs --paqvilo ../../.portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs
```

When you see the line below, open the [simulated customer portal][local-portal] at `http://127.0.0.1:8101/`.
Use `127.0.0.1` throughout. The simulator expects that exact address.

[local-portal]: http://127.0.0.1:8101/

```text
{"ready":true,"environment":"…/.portaqor/environment/81/environment.json","control":"http://127.0.0.1:8105"}
```

`SAMPLE_PORTS` holds the first digits of the ports, `81` by default, so several environments can run side by side:

```bash
SAMPLE_PORTS=82 docker compose -f compose.mirage.yml up -d --wait           # ports 8200 to 8232
SAMPLE_PORTS=82 node tools.mjs claims ada customers                         # every command takes it
```

Without internet, add `-f compose.offline.yml`; tests then run in a container that joins the network of `net`.

| Port | What |
| --- | --- |
| 8100 | Your backend (`SAMPLE_BACKEND_URL` changes it) |
| 8101, 8102, 8103 | Portals `customers` (standard data model), `partners` (enhanced), `suppliers` (enhanced authorization) |
| 8105 | Control address, for tests |
| 8110, 8111 | Dataverse of `main`, HTTP and TLS |
| 8121 | Portal `field` of the second organization |
| 8130, 8131 | Dataverse of `second` |

`node tools.mjs describe` prints all addresses and ids.

### Run the sample backend

The sample pages `/cases`, `/orders` and `/status` call it. Start Mirage without Docker for this, because the Docker start
holds port 8100. You need PostgreSQL and the .NET SDK:

```bash
docker run -d --name pq-postgres -p 127.0.0.1:5432:5432 -e POSTGRES_HOST_AUTH_METHOD=trust postgres:18-alpine
node tools.mjs keys ../Sample.Host/keys
export ConnectionStrings__Portaqor="Host=127.0.0.1;Database=postgres;Username=postgres"
dotnet run --project ../Sample.Host -- upgrade
dotnet run --project ../Sample.Host            # http://127.0.0.1:8100, stop with Ctrl+C
docker rm -f pq-postgres                       # when you are done
```

With Docker, run the [complete system](try.md) instead. The client ID is `portaqor` on every portal.

## Start everything with one command

The tool `Portaqor.Tool` runs your own application with your simulator. You need the .NET SDK, and either PostgreSQL 16 or later
or Docker. In the folder of your solution:

```bash
dotnet new tool-manifest
dotnet tool install Portaqor.Tool
dotnet portaqor dev --project src/ServiceDesk \
  --portal http://127.0.0.1:8101 --dataverse http://127.0.0.1:8110 \
  --set Portaqor:Site:ClientId=portaqor \
  -- node simulator/start.mjs
```

It builds your project, fetches the portal's public key, starts a temporary PostgreSQL server, runs your application's
`upgrade` command and starts the application. It prints `Ready: http://127.0.0.1:8100` only after a successful response
from `/health/ready`. Stopping the simulator shuts down the application and removes the database, even if the application
has yet to become ready. Ctrl+C also stops a simulator launched by the tool.

Use loopback origins such as `http://127.0.0.1:8101` for the portal and Dataverse. Omit credentials, paths, query strings
and fragments. The tool does not follow redirects when fetching the key or checking readiness.

| Option | What it does |
| --- | --- |
| `--project` | Project file or folder. Default: the current folder |
| `--portal`, `--dataverse` | Address in the simulator, on this computer. Default: `MIRAGE_PORTAL_ORIGIN` and `MIRAGE_DATAVERSE_ORIGIN` |
| `--set` | A setting of your application, as `<key>=<value>`. Repeat it |
| `--port` | Port of your application. Default: `PORT`, or 8100 |
| `--postgres` | A PostgreSQL program folder, relative to the current directory or absolute, or a Docker image such as `postgres:18-alpine` |
| `--configuration` | Build configuration. Default: `Debug` |
| `--startup-timeout` | Seconds to wait for each portal key and separately for application readiness. Defaults to 120. Build and database setup take their own time |
| `--simulator-grace` | Seconds the first portal can stay down before shutdown. Defaults to 3. Use 0 to let a separately managed simulator restart at any time |
| `--verify-portal-tls` | Require HTTPS and a trusted certificate on every portal when fetching keys. By default the tool also accepts a self-signed certificate for the loopback host if it matches the name, is in date and has no other validation errors |
| `--` | The command that starts the simulator. Without it, the simulator runs already |

With `--simulator-grace 0` the tool skips the portal connection check. A simulator launched after `--`
still ends the run when its process exits. Ctrl+C and application exit still remove the database.

With `Portaqor:Sites` and `Portaqor:Environments`, repeat `--portal` and `--dataverse` with the names:
`--portal customers=http://127.0.0.1:8101 --portal partners=http://127.0.0.1:8102`.

The tool sets the connection string, the address of Dataverse, `Issuer`, `Origin` and `PublicKeys` of each site,
`Portaqor:Proxy:None`, the address to listen on, and `AZURE_POD_IDENTITY_AUTHORITY_HOST`, where Azure.Identity gets tokens for a
managed identity from the simulator. They win over the files of your application. The rest, such as `WebsiteId`,
`PermissionModel` and the client IDs of the identities, stays in `appsettings.Development.json` or comes with `--set`.

**As a companion.** Mirage can also start your application itself, and give it the port and the addresses:

```yaml
profiles:
  local:
    companionServices:
      - name: backend
        command: [dotnet, portaqor, dev, --project, src/ServiceDesk]
        readinessPath: /health/ready
        stdin: pipe
        logFile: true
```

`stdin: pipe` tells the tool when Mirage was killed. Do not put a password or key into `--set`: other programs on your computer
can see the arguments. Use an environment variable, which your application inherits.

## People

Choose the person on the sign-in page. `describe` lists every contact.

| Who | What they may do |
| --- | --- |
| `ada` | Cases of the account North on `customers`: read, change, create, delete. Imports orders |
| `bram` | Reads the cases of North and changes his own. Approves imports |
| `cleo` | No explicitly assigned web role. Reads her own rows in South |
| `petra` | No case from the portal; administrator of a group by the table `smp_access` |
| `jonas` | Creates and edits his own cases on `suppliers` (enhanced authorization) |
| `kaia` | Reads the cases of South on `suppliers` (enhanced authorization) |
| `ada2` | Same name and email as `ada`, in the other organization |
| `admin`, `teamadmin` | Portaqor Admin, assigned directly to `admin` and through a team to `teamadmin` |
| `viewer` | Portaqor Viewer, with read-only access to the staff page |
| `neither` | Basic User with no access to the staff page |

## Make a call

```bash
TOKEN=$(curl -s -X POST -H 'X-Sample: 1' -d '["ada","customers"]' http://127.0.0.1:8105/token | tr -d '"')
curl -s -X POST http://127.0.0.1:8100/v1/customers/operations/case.list \
  -H "Authorization: Bearer $TOKEN" -H 'Origin: http://127.0.0.1:8101' \
  -H 'Portaqor-Client: 1.0.0' -H 'Content-Type: application/json' -d '{}'
```

It returns the three cases of the account of `ada`. `node tools.mjs claims ada customers` shows what the token says.

## Change things while it runs

```bash
node tools.mjs revoke ada customers 'Case Manager'        # take a web role away, and give it back
node tools.mjs grant ada customers 'Case Manager'
node tools.mjs permission customers 'Account cases read' '{"read":false}'   # without the JSON: restores it
node tools.mjs mapping cora suppliers                     # the mapped user of enhanced authorization
node tools.mjs signing-key field b
node tools.mjs webhooks                                   # the steps of the sample, see "A webhook"
node tools.mjs plugin                                     # the plug-in step of the sample
node tools.mjs rows smp_tag '[{"smp_tagid":"7a600000-0000-4000-8000-0000000000ff","smp_name":"New"}]'   # many rows at once
node tools.mjs throttle 100                               # then 429 with Retry-After; "off" ends it
node tools.mjs fault 503                                  # every request fails; "off" ends it
node tools.mjs reset
node tools.mjs restart
```

`node tools.mjs` without a command lists all. A test sends the same commands to the control address: `POST /<command>` with a
JSON array of arguments and the header `X-Sample`; `token` and `cookie` exist only there. `reset` restores rows, roles,
permissions, webhooks, limits and faults.

Set `SAMPLE_ENVIRONMENT` to the generated `environment.json` when you use automatic ports or a subset of organizations.
The tools check the description against the local model and rebuild simulator addresses from the port numbers.
Keep that file unchanged. The commands use loopback addresses and do not follow redirects. For a backend on another
host, set `SAMPLE_BACKEND_URL` explicitly when starting Mirage and when using the `call` command.

After `restart`, or any new start of Mirage, restart your backend: its Dataverse token is from the old start, and calls
answer 503 `unavailable`. After you remove the work folder or volume, write the keys again with
`node tools.mjs keys ../Sample.Host/keys`.

To change people, tables, permissions or rows, copy `samples/environment` into your project and edit
[`mirage/model.mjs`](../../samples/environment/mirage/model.mjs). `start.mjs --page <file.html>` serves your own page at
`/my-page`.

## Use it in a test

Start with `--ports auto`, wait for the ready line and use the control address. For this [xunit.v3](https://xunit.net)
test, set `SAMPLE_FOLDER` and `SAMPLE_PAQVILO` to absolute paths from the repository root.

```bash
export SAMPLE_FOLDER="$PWD/samples/environment"
export SAMPLE_PAQVILO="$PWD/.portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs"
dotnet new console -o ../SampleTests && cd ../SampleTests &&
dotnet add package xunit.v3
```

`global.json`, beside the project:

```json
{ "test": { "runner": "Microsoft.Testing.Platform" } }
```

`Program.cs`:

<!-- example: none -->
```csharp
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;

public sealed class CasesTests
{
    [Fact]
    public async Task Ada_sees_the_three_cases_of_her_account()
    {
        var sample = Environment.GetEnvironmentVariable("SAMPLE_FOLDER")!;
        var paqvilo = Environment.GetEnvironmentVariable("SAMPLE_PAQVILO")!;
        var work = Directory.CreateTempSubdirectory("mirage-").FullName;

        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true };
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) start.KillOnParentExit = true;
        foreach (var argument in new[] { Path.Combine(sample, "mirage", "start.mjs"), "--ports", "auto", "--work", work, "--paqvilo", paqvilo })
            start.ArgumentList.Add(argument);
        using var mirage = Process.Start(start)!;
        try
        {
            JsonNode? ready = null;
            while (ready is null && await mirage.StandardOutput.ReadLineAsync(TestContext.Current.CancellationToken) is { } line)
                if (line.StartsWith("""{"ready":""")) ready = JsonNode.Parse(line);
            Assert.NotNull(ready);
            _ = mirage.StandardOutput.ReadToEndAsync();    // keeps the pipe empty

            using var control = new HttpClient { BaseAddress = new($"{ready["control"]}"), DefaultRequestHeaders = { { "X-Sample", "1" } } };
            using var answer = await control.PostAsJsonAsync("portal", new[] { "ada", "customers", "/_api/smp_cases?$select=smp_number" },
                TestContext.Current.CancellationToken);
            var cases = await answer.Content.ReadFromJsonAsync<JsonNode>(TestContext.Current.CancellationToken);

            Assert.Equal(3, cases!["body"]!["value"]!.AsArray().Count);
        }
        finally
        {
            mirage.Kill(entireProcessTree: true);    // Windows would leave the Mirage processes running
            await mirage.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
    }
}
```

Run it with `dotnet test`. Share one environment between the tests that only read.

## In CI

On a Linux GitHub Actions runner, add these steps after checking out Portaqor.

```yaml
- uses: actions/setup-node@8fccf151e3ba8038c300f83b40c8fd1e94f9c5ce # v7.2.0
  with:
    node-version: 26
- run: bash eng/install-paqvilo.sh
- run: cd src/client && npm ci --ignore-scripts && npm run build
- run: |
    node samples/environment/mirage/start.mjs --paqvilo .portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs > mirage.log &
    timeout 120 sh -c 'until node samples/environment/mirage/start.mjs --check; do sleep 2; done'
```

## Differences from a real portal

Check these on a real site before you rely on them:

- Whether the portal accepts your certificate, client ID and content security policy.
- The issuer in the tokens, above all with a custom domain.
- The rows that your table permissions give. On a real site with enhanced authorization, a change takes minutes to apply
  (`SAMPLE_RECORD_FILTER_DELAY` adds such a delay).
- Synchronous plug-ins and flows of your environment, which Mirage does not run.
- Speed and request limits.
