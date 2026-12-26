using Portaqor;

namespace CrashHost;

public sealed record Note(Guid Id, string Text);

/// <summary>The same for this program and for the test, which compiles this file too.</summary>
public static class Registrations
{
    /// <summary>A handler that gets this text never ends after its write.</summary>
    public const string Hangs = "hangs";

    public static void Add(PortaqorBuilder p) => p.Operation<Note, None>("case.note")
        .OnRecord("smp_case", input => input.Id, Privilege.Read | Privilege.Write).Allow(Rule.Baseline()).Writes("smp_note").TimeLimit(TimeSpan.FromSeconds(3))
        .Handle(async (context, input, cancellationToken) =>
        {
            await context.Record.UpdateAsync(new { smp_note = input.Text }, cancellationToken);
            if (input.Text == Hangs) await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            return None.Value;
        });
}
