using Microsoft.Extensions.DependencyInjection;

namespace Portaqor.Hosting;

/// <summary>Runs a check of the host among those of Portaqor.</summary>
internal sealed class HostCheck<TCheck>(IServiceScopeFactory scopes) : IStartupCheck where TCheck : class, IStartCheck
{
    public int Order => 60;

    public string Name => typeof(TCheck).Name;

    public async Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var own = new StartCheckReport();
        await scope.ServiceProvider.GetRequiredService<TCheck>().CheckAsync(own, cancellationToken);
        // With the name, because the host knows its checks by it.
        foreach (var error in own.Errors) report.Error($"{Name}: {error}");
        foreach (var warning in own.Warnings) report.Warning($"{Name}: {warning}");
        foreach (var reason in own.WaitingFor) report.Waiting($"{Name}: {reason}");
    }
}
