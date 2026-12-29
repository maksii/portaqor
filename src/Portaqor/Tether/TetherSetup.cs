using Microsoft.Extensions.DependencyInjection;
using Portaqor.Hosting;

namespace Portaqor.Tether;

/// <summary>Registers the module Tether.</summary>
internal static class TetherSetup
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<DataverseTokens>();
        services.AddSingleton<DataverseClient>();
        services.AddSingleton<ITableCatalog, TableCatalog>();
        services.AddSingleton<QueryCompiler>();
        services.AddSingleton<DataverseReader>();
        services.AddSingleton<ValueWriter>();
        services.AddSingleton<DataverseWriter>();
        services.AddSingleton<ChosenRows>();
        services.AddSingleton<NoteFiles>();
        services.AddSingleton<ChangeReader>();
        services.AddSingleton<PageTokens>();
        services.AddSingleton<SiteSettingReader>();
        services.AddSingleton<IApplicationConnection, ApplicationConnection>();
        services.AddSingleton<IDataverseConnection, DataverseConnection>();
        services.AddSingleton<DataverseTools>();
        services.AddSingleton<IDataverseFactory, DataverseFactory>();
        services.AddSingleton<IEnvironmentCheck, SignInCheck>();
        services.AddSingleton<IEnvironmentCheck, NamesCheck>();
        services.AddSingleton<IDependencyHealth, DataverseHealth>();
    }
}
