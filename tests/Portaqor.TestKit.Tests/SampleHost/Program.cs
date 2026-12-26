// A tiny host for the tests of ProductProcess. It counts while it runs, so a test sees whether it is frozen.
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var count = 0;
using var timer = new Timer(_ => Interlocked.Increment(ref count), null, 0, 10);
if (app.Configuration["Sample:Fail"] == "true") throw new InvalidOperationException("The sample was told to fail.");
app.MapGet("/health/ready", () => "ready");
app.MapGet("/count", () => count);
app.MapGet("/setting", (IConfiguration configuration) => configuration["Sample:Text"]);
app.Lifetime.ApplicationStopping.Register(() => Console.WriteLine("The sample stops in good order."));
await app.RunAsync();
return 7;
