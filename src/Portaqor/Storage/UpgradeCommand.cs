using Portaqor.Hosting;

namespace Portaqor.Storage;

/// <summary><c>upgrade</c>: the only thing that changes the schema. Run it before the new version starts, with the role that owns the schema.</summary>
internal sealed class UpgradeCommand(Migrator migrator) : IPortaqorCommand
{
    private const string Role = "--service-role";

    public string Name => "upgrade";

    public IReadOnlyList<string> Usage { get; } =
        [$"upgrade [{Role} NAME]    Brings the database to this version, and gives an existing role the rights of the service."];

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken)
    {
        var role = arguments switch
        {
            [] => null,
            [Role, var name] when name.Length > 0 && !name.StartsWith('-') => name,
            _ => throw new CommandUsageException($"upgrade takes only {Role} NAME."),
        };
        await migrator.RunAsync(Migration.All, role, output.WriteLine, cancellationToken);
        return 0;
    }
}
