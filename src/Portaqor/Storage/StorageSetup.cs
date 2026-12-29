using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Storage;

/// <summary>Registers the module Storage.</summary>
internal static class StorageSetup
{
    public static void Add(IServiceCollection services, PortaqorBuilder registered)
    {
        services.AddSingleton<WorkUnits>();
        services.AddSingleton<PostgresDatabase>();
        services.AddSingleton<IDatabase>(provider => provider.GetRequiredService<PostgresDatabase>());
        services.AddSingleton<ChangeSignal>();
        services.AddSingleton<IChangeSignal>(provider => provider.GetRequiredService<ChangeSignal>());
        services.AddSingleton<Instance>();
        services.AddSingleton<IInstance>(provider => provider.GetRequiredService<Instance>());

        services.AddSingleton<Migrator>();
        services.AddSingleton<IPortaqorCommand, UpgradeCommand>();
        services.AddSingleton<ContactData>();
        services.AddSingleton<IPortaqorCommand, ContactCommand>();
        services.AddSingleton<IStartupCheck, DatabaseCheck>();
        services.AddSingleton<IDependencyHealth, DatabaseHealth>();
        foreach (var table in TableRetention.Tables)
        {
            services.AddSingleton<IRetentionTask>(provider =>
                new TableRetention(provider.GetRequiredService<IDatabase>(), provider.GetRequiredService<PortaqorSettings>().Retention, table));
        }

        foreach (var task in registered.RetentionTasks)
        {
            services.AddSingleton<IRetentionTask>(provider => new HostRetention(
                task.Name, task.Every, task.Run, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<PostgresDatabase>()));
        }

        // The name separates these keys from those of other applications and must be the same in every instance, wherever its files are.
        services.AddDataProtection().SetApplicationName("Portaqor");
        services.AddOptions<KeyManagementOptions>().Configure<IDatabase>((options, database) => options.XmlRepository = new ProtectionKeyStore(database));
        // It asks for the keys before the first port opens, which waits for a database that is away and logs an error. They are read when a page token
        // is first needed. A host that calls AddDataProtection after AddPortaqor gets the warm-up back, with nothing worse than that wait.
        foreach (var warmUp in services.Where(service => service.ImplementationType?.Name == "DataProtectionHostedService").ToList()) services.Remove(warmUp);

        // The first started is the last stopped: the row says "stopped" when everything else has ended.
        services.AddHostedService<InstanceService>();
        services.AddHostedService<ChangeListener>();
        services.AddHostedService<RetentionRunner>();
    }
}
