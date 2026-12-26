namespace Portaqor.Hosting;

/// <summary>
/// <c>check</c>: everything that a start checks, without serving. What cannot be reached is an error here, because nobody waits.
/// </summary>
internal sealed class CheckCommand(PortaqorModel model, StartupService startup) : IPortaqorCommand
{
    public string Name => "check";

    public IReadOnlyList<string> Usage { get; } = ["check    Checks configuration, registrations, database and Dataverse, and exits."];

    public async Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken)
    {
        if (arguments.Count > 0) throw new CommandUsageException("check takes no arguments.");
        foreach (var note in RegistrationNotes.Of(model)) await output.WriteLineAsync($"note: {note}", cancellationToken);
        var round = await startup.RunAsync(cancellationToken);
        foreach (var warning in round.Warnings) await output.WriteLineAsync($"warning: {warning}", cancellationToken);
        foreach (var error in round.Errors.Concat(round.Waiting)) await output.WriteLineAsync($"error: {error}", cancellationToken);
        var failed = round.Errors.Count + round.Waiting.Count;
        await output.WriteLineAsync(failed == 0 ? "Everything is in order." : $"Errors: {failed}.", cancellationToken);
        return failed == 0 ? 0 : 1;
    }
}
