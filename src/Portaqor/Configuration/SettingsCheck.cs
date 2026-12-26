using Portaqor.Hosting;

namespace Portaqor.Configuration;

/// <summary>Says at the start, and in the command <c>check</c>, which settings are still written under an old name.</summary>
internal sealed class SettingsCheck(PortaqorSettings settings) : IStartupCheck
{
    public int Order => 60;

    public Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        foreach (var warning in settings.Warnings) report.Warning(warning);
        return Task.CompletedTask;
    }
}
