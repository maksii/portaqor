using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Portaqor.Calls;
using Portaqor.Echo;
using Portaqor.Files;
using Portaqor.Pipeline;
using Portaqor.Rift;
using Portaqor.Scry;
using Portaqor.Sigil;
using Portaqor.Storage;
using Portaqor.Tether;
using Portaqor.Threshold;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Hosting;

/// <summary>
/// Registers everything. Each module has one class <c>{Module}Setup</c> with an <c>Add</c> method.
/// Modules take validated settings and registrations from DI.
/// </summary>
internal static class HostingSetup
{
    public static void Add(IServiceCollection services, PortaqorBuilder registered)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(registered);
        services.AddSingleton<PortaqorModel>();
        services.AddSingleton(provider => provider.GetRequiredService<PortaqorModel>().Require().Settings);
        services.AddSingleton<IStartupCheck, Configuration.SettingsCheck>();
        services.AddSingleton(provider => provider.GetRequiredService<PortaqorModel>().Require().Sites);
        services.AddSingleton(provider => provider.GetRequiredService<PortaqorModel>().Require().Registrations);
        services.AddSingleton<CallFactory>();
        services.AddSingleton<StartupState>();
        services.AddSingleton<Notices>();
        services.AddSingleton<DependencyStates>();

        // Jobs are given back within 25 seconds after the signal to stop. A shorter time of the host would cut that off.
        services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));

        // First of all hosted services, so that nothing runs before the checks. Only the upgrade of a development environment comes before them.
        services.AddHostedService<AutomaticUpgrade>();
        services.AddSingleton<StartupService>();
        services.AddHostedService(provider => provider.GetRequiredService<StartupService>());
        services.AddSingleton<PortalCheck>();
        services.AddSingleton<IPortaqorCommand, CheckCommand>();
        services.AddSingleton<ContractCommand>();
        services.AddSingleton<IPortaqorCommand>(provider => provider.GetRequiredService<ContractCommand>());

        StorageSetup.Add(services, registered);
        ScrySetup.Add(services);
        SigilSetup.Add(services);
        TetherSetup.Add(services);
        ThresholdSetup.Add(services);
        VestigeSetup.Add(services);
        TraverseSetup.Add(services);
        EchoSetup.Add(services);
        RiftSetup.Add(services);
        FilesSetup.Add(services);
        PipelineSetup.Add(services);
        RedactedLogger.Register(services, typeof(HostingSetup).Assembly);
    }
}
