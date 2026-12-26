using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Portaqor.Hosting;
using Portaqor.Storage;

namespace Portaqor.Files;

/// <summary>Registers the module Files.</summary>
internal static class FilesSetup
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<IFileOperations, FileOperations>();
        services.AddSingleton<NoteSettings>();
        services.AddSingleton<IEnvironmentCheck, NotesCheck>();
        services.AddSingleton<IIncomingFiles, IncomingFiles>();
        services.AddSingleton<TemporaryFiles>();
        services.AddSingleton<IRetentionTask, FileSweep>();
        services.AddSingleton<IStartupCheck, FilesCheck>();
        // The built-in store is there in any case, because it may still hold files from before the host registered its own.
        services.AddSingleton<PostgresFileStore>();
        services.TryAddSingleton<ITemporaryFileStore>(provider => provider.GetRequiredService<PostgresFileStore>());
    }
}
