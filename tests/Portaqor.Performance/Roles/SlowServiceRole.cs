namespace Portaqor.Performance.Roles;

/// <summary>An outside service that answers every request after 30 seconds.</summary>
internal static class SlowServiceRole
{
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(30);

    public static async Task<int> RunAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        await using var app = builder.Build();
        app.Run(async context =>
        {
            await Task.Delay(Delay, context.RequestAborted);
            await context.Response.WriteAsync("42", context.RequestAborted);
        });
        await app.RunAsync("http://0.0.0.0:8080");
        return 0;
    }
}
