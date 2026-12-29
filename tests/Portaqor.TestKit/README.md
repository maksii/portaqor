# Portaqor test kit

The fixtures that the tests of Portaqor use. It is not a published package. The fakes and `FreePort` are in the published
package [Portaqor.Testing](../../src/Portaqor.Testing/README.md), which this library references.

| Part | What it is |
| --- | --- |
| `FakeDataverse` | One Dataverse organization in memory with an HTTP address: tables, rows, security roles, users, Power Pages sites, webhooks |
| `PowerPagesSite` | Web roles and table permissions in either data model. `Allows` says who may do what, computed without Portaqor |
| `FakePortal` | Signing keys, valid and hostile tokens, token and public key addresses |
| `FakeReceiver`, `FakeService` | A webhook receiver and an outside system, with scripted failures |
| `PostgresFixture`, `PostgresServer` | One PostgreSQL for all tests with a new database each, or a separate server that a test can kill and pause |
| `MirageFixture` | The [sample environment](../../docs/guides/paqvilo.md) on free ports |
| `ProductProcess` | A built host as its own process: stop, kill, freeze |
| `Eventually`, `Requirement` | Small helpers |

## Dataverse

```csharp
await using var dataverse = await new FakeDataverse().StartAsync();
dataverse.Table("smp_Case", t => t
    .Text("smp_Number", 20)
    .Lookup("smp_ContactId", "contact", "smp_contact_smp_case")
    .Key("smp_NumberKey", "smp_number"), name: "smp_Title");
var ada = dataverse.Add("contact", new { firstname = "Ada", lastname = "Example" });
var row = dataverse.Add("smp_case", new { smp_title = "Pump", smp_contactid = ada });

var site = dataverse.Site("customers", DataModel.Standard);
var reader = site.Role("Reader");
site.Permission("Own cases", "smp_case", Scope.Contact, Rights.Read, [reader], "smp_contact_smp_case");
site.Assign(ada, reader);

dataverse.Requests.Clear();
// ... run the product with dataverse.Url and dataverse.ManagedIdentity ...
Assert.Single(dataverse.Requests.For("smp_case"));

dataverse.Faults.On("smp_case", Fault.DropAfterwards(), times: 1);   // done, but the answer is lost
dataverse.Faults.Next(Fault.Throttled(TimeSpan.FromSeconds(5)));
```

`FakeDataverse` answers 501 with the name of what it does not simulate, such as aggregates, fiscal periods, `valueof` or
changes of metadata. `ComparisonTests` sends the same requests to it and to Mirage; add a request there when Portaqor uses a
new part of the Web API.

## Fixtures

```csharp
[assembly: AssemblyFixture(typeof(PostgresFixture))]
[assembly: AssemblyFixture(typeof(MirageFixture))]

public sealed class JobTests(PostgresFixture postgres)
{
    // The first call builds the template. Every other database is a copy and takes less than a second.
    Task<string> DatabaseAsync() => postgres.CreateDatabaseAsync("schema-1", MigrateAsync);
}
```

## Settings

| Variable | Effect |
| --- | --- |
| `PORTAQOR_TESTS_NO_SKIP=1` | Without Docker, Node.js or Paqvilo a test fails instead of being skipped |
| `PORTAQOR_TESTS_NAME` | Goes into container names, `pq-<name>-...` |
| `PORTAQOR_TEST_POSTGRES=16-alpine` | Another PostgreSQL than the newest |
| `PORTAQOR_PAQVILO` | Overrides the [installed CLI](../../docs/guides/paqvilo.md#get-it) path `.portaqor/simulator/node_modules/paqvilo/bin/paqvilo.mjs` |

For crash tests use `PostgresServer.StartAsync(name, durable: true)`, so a killed server keeps what it confirmed.
