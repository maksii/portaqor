namespace Portaqor.Hosting;

/// <summary>
/// <c>check</c>: everything that a start checks, without serving. What cannot be reached is an error here, because nobody waits.
/// </summary>
internal sealed class CheckCommand(PortaqorModel model, StartupService startup, PortalCheck portal) : IPortaqorCommand
{
    private const string PublicUrl = "--public-url";

    public string Name => "check";

    public IReadOnlyList<string> Usage { get; } = 
    [
        "check [--public-url URL]    Checks configuration, registrations, database and Dataverse, and exits. With the address that pages call, also the settings of the portals.",
    ];

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken)
    {
        var options = new CommandArguments(arguments, PublicUrl);
        if (options.Values.Count > 0) throw new CommandUsageException($"check takes only {PublicUrl}.");
        var publicUrl = options[PublicUrl] is { } text ? Address(text) : null;
        foreach (var note in RegistrationNotes.Of(model)) await output.WriteLineAsync($"note: {note}", cancellationToken);
        var round = await startup.RunAsync(cancellationToken);
        // Asked last, because it needs the sign-in that the round checks.
        var portals = publicUrl is null ? ([], []) : await portal.RunAsync(publicUrl, cancellationToken);
        foreach (var warning in round.Warnings.Concat(portals.Unchecked)) await output.WriteLineAsync($"warning: {warning}", cancellationToken);
        var errors = round.Errors.Concat(round.Waiting).Concat(portals.Faults).ToList();
        foreach (var error in errors) await output.WriteLineAsync($"error: {error}", cancellationToken);
        var failed = errors.Count;
        await output.WriteLineAsync(failed == 0 ? "Everything is in order." : $"Errors: {failed}.", cancellationToken);
        return failed == 0 ? 0 : 1;
    }

    /// <summary>What <c>createClient</c> takes as <c>url</c>.</summary>
    private static Uri Address(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var url) && (url.Scheme is "https" || (url.Scheme is "http" && url.IsLoopback)) && url is { UserInfo: "", Query: "", Fragment: "" }
            ? url
            : throw new CommandUsageException($"{PublicUrl} needs the address that pages call, such as https://api.example.com.");
}
