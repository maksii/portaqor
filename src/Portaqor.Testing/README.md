# Portaqor.Testing

Test an application built on [Portaqor](https://www.nuget.org/packages/Portaqor) without a portal, Dataverse or a
Microsoft account. Your registrations run in the real host, in the process of your test, with a fake Dataverse, a fake
portal that signs the tokens, and a PostgreSQL database for each host.

## Install

In your .NET 11 test project, install the same version as the core package. This package requires that exact version.

```bash
dotnet add package Portaqor.Testing
```

## Write a test

```csharp
await using var env = await PortaqorTestHost.StartAsync(p => p.Add<OrderModule>(), options, cancel);
var ada = env.Dataverse.Contact("Ada Example", role: "Order Manager");

var job = await env.PageClient(ada).StartJobAsync("order.copy", new CopyOrder(order), cancel);
await job.WaitAsync(JobState.Succeeded, cancel);
env.AssertNotStored("Ada Example");
```

For unit tests without a host and a database, `EngineDouble` runs a handler with the rules of the job engine.

It works with any test framework. PostgreSQL 16 or later comes from installed programs, Docker or a connection string.

[Testing guide](../../docs/guides/testing.md) · [Reference](../../docs/contracts.md#test-host) ·
[Report an issue](https://github.com/maksii/portaqor/issues) · [MIT license](../../LICENSE)
