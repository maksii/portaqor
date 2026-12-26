using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Vestige;

namespace Portaqor.Storage;

/// <summary><c>contact</c>: for a person who asks for the stored data or its deletion.</summary>
internal sealed class ContactCommand(ContactData data, SiteRegistry sites) : IPortaqorCommand
{
    public string Name => "contact";

    public IReadOnlyList<string> Usage { get; } =
    [
        $"contact export CONTACT-ID [{CommandArguments.Environment} NAME]    Writes everything that is stored about one contact as JSON.",
        $"contact erase CONTACT-ID [{CommandArguments.Environment} NAME]    Cancels the jobs of one contact and erases the stored data.",
    ];

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken)
    {
        var read = new CommandArguments(arguments, CommandArguments.Environment);
        if (read.Values is not [var action and ("export" or "erase"), var text]) throw new CommandUsageException("contact needs export or erase, and the ID of the contact.");
        if (!Guid.TryParse(text, out var contactId) || contactId == Guid.Empty) throw new CommandUsageException("The ID of the contact is not a GUID.");
        var environment = read.RequireEnvironment(sites);
        if (action == "export")
        {
            await data.ExportAsync(environment, contactId, output, cancellationToken);
            return 0;
        }

        var entry = AuditEntry.ForCommand(environment, null, "contact.erase");
        await data.EraseAsync(entry, contactId, output.WriteLine, cancellationToken);
        await output.WriteLineAsync($"Everything about this contact is erased in {environment}. The audit has it under {entry.Reference}.", cancellationToken);
        return 0;
    }
}
