using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Hosting;

namespace Portaqor.Scry;

/// <summary>Registers the module Scry.</summary>
internal static class ScrySetup
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<IRedactor, Redactor>();
        services.AddSingleton<JournalQueue>();
        services.AddSingleton<IRequestJournal, RequestJournal>();
        services.AddSingleton<ILoggerProvider, LogCapture>();
        services.AddSingleton<LogSwitches>();
        services.AddSingleton<ILogSwitches>(provider => provider.GetRequiredService<LogSwitches>());
        services.AddSingleton<IPortaqorCommand, LogCommand>();
        services.AddHostedService<JournalWriter>();
        services.AddHostedService<LogSwitchReader>();
        services.AddHostedService<DatabaseMetrics>();
    }
}
