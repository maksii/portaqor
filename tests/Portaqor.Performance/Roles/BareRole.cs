using System.Text.Json;

namespace Portaqor.Performance.Roles;

/// <summary>
/// The platform alone, without Portaqor: a web server that reads the body of a call of <c>ping</c> and answers with its text. What it cannot
/// do under a load, no product on the same platform can.
/// </summary>
internal static class BareRole
{
    public static async Task<int> RunAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        await using var app = builder.Build();
        app.MapGet("/health/ready", () => "ready");
        app.MapPost("/v1/{site}/operations/{name}", async (HttpContext http) =>
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body, default, http.RequestAborted);
            await http.Response.WriteAsJsonAsync(body.RootElement, http.RequestAborted);
        });
        await app.RunAsync("http://0.0.0.0:8080");
        return 0;
    }
}
