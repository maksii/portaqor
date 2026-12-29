// The simulator command used by the local development tool tests, on Windows as well as Unix.
if (args is ["wait-for", var marker])
{
    while (!File.Exists(marker)) await Task.Delay(100);
    return 0;
}

// A tiny host for the tests of ProductProcess. It counts while it runs, so a test sees whether it is frozen.
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var count = 0;
using var timer = new Timer(_ => Interlocked.Increment(ref count), null, 0, 10);
if (app.Configuration["Sample:Fail"] == "true") throw new InvalidOperationException("The sample was told to fail.");
app.MapGet("/health/ready", () => "ready");
app.MapGet("/count", () => count);
app.MapGet("/setting", (IConfiguration configuration) => configuration["Sample:Text"]);
// For the test that kills a process with a temporary PostgreSQL. It is not disposed here, so the end of the process has to do it.
var postgres = app.Configuration["Sample:Postgres"] is { } source ? await Portaqor.Testing.TemporaryPostgres.StartAsync(source.Length > 0 ? source : null, "", default) : null;
app.MapGet("/postgres", () => postgres?.ConnectionString);
app.Lifetime.ApplicationStopping.Register(() => Console.WriteLine("The sample stops in good order."));
await app.RunAsync();
return 7;
