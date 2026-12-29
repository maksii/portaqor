using Microsoft.Extensions.DependencyInjection;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;

namespace Portaqor.Files;

/// <summary>Whether every accepted file could be scanned and stored.</summary>
internal sealed class FilesCheck(IServiceProviderIsService services, PortaqorSettings settings, Registrations registrations) : IStartupCheck
{
    public int Order => 60;

    public Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        var isScanned = services.IsService(typeof(IFileScanner));
        if (!isScanned) CheckScanner(report);
        CheckSpace(report, isScanned);
        return Task.CompletedTask;
    }

    private void CheckScanner(StartupReport report)
    {
        if (settings.Files.RequireScanner) report.Error($"Portaqor:Files:RequireScanner is set, but no {nameof(IFileScanner)} is registered.");
        else
        {
            foreach (var call in registrations.Jobs.Values.Concat<CallDefinition>(registrations.Operations.Values))
                if (call.File?.Inspection?.RequireScanner is true) report.Error($"{call.Label}: RequireScanner needs a registered {nameof(IFileScanner)}.");
        }
    }

    private void CheckSpace(StartupReport report, bool isScanned)
    {
        var files = settings.Files;
        // Without a scanner and a check of its own the file of an operation is passed on and never stored.
        var stored = registrations.Jobs.Values.Concat<CallDefinition>(registrations.Operations.Values.Where(operation => isScanned || operation.File?.Check is not null))
            .Where(definition => definition.File is not null);
        foreach (var definition in stored)
        {
            var mb = definition.File!.MaxBytes / (1024 * 1024);
            var owner = definition.Public is null ? files.PerContactMb : (long)files.PerSiteMb * settings.Limits.PublicCapacityPercent / 100;
            var space = Math.Min(owner, Math.Min(files.PerSiteMb, files.TotalMb));
            if (mb > files.MaxMb) report.Error($"{definition.Label}: every file waits in temporary storage first, but {mb} MB is more than Portaqor:Files:MaxMb ({files.MaxMb} MB).");
            else if (mb > space) report.Error($"{definition.Label}: a file of {mb} MB never fits into the temporary space of its owner, which is {space} MB. See Portaqor:Files.");
        }
    }
}
