using Microsoft.Extensions.DependencyInjection;
using Portaqor.Storage;

namespace Portaqor.IntegrationTests.PageCalls;

/// <summary>The shared limits count in windows of whole minutes and hours, and a run across a border lets a few more through.</summary>
internal static class LimitWindow
{
    /// <summary>Waits until the running minute of the database, and with it the hour, has at least this much left.</summary>
    public static async Task HasLeftAsync(Product product, TimeSpan needed)
    {
        var token = TestContext.Current.CancellationToken;
        await using var command = product.Services.GetRequiredService<IDatabase>().Source.CreateCommand("SELECT 60 - mod(extract(epoch FROM clock_timestamp()), 60)::float8");
        var left = (double)(await command.ExecuteScalarAsync(token))!;
        if (left < needed.TotalSeconds) await Task.Delay(TimeSpan.FromSeconds(left), token);
    }
}
