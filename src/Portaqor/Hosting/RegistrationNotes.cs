using Portaqor.Definitions;

namespace Portaqor.Hosting;

/// <summary>What reviewers and operators should know about the registrations: allowed, but open.</summary>
internal static class RegistrationNotes
{
    public static IEnumerable<string> Of(PortaqorModel model)
    {
        foreach (var call in model.Registrations.Calls.OrderBy(call => call.Label, StringComparer.Ordinal))
        {
            var data = call.Data;
            if (call.Public?.Limits is { } limits)
            {
                yield return $"{call.Label} is public. Limits: {limits.BodyKb} KB, {limits.Seconds} s, {limits.PerAddressPerMinute} a minute for each address, "
                    + $"{limits.PerReferencePerHour} an hour for each reference. Rule: {data.Rule}.";
            }

            // Nobody checks this ID, so the reason must hold.
            if (data.Target is TargetKind.None && call.Input.HasId) yield return $"{call.Label} has no record, but its input has an ID that nothing checks. Its reason: {data.Reason}";
            if (IsOpen(data) is { } open) yield return open;
            if (Also(data) is { } also) yield return also;
        }

        // A live scope sends the events and messages of a row to everybody who passes its rule.
        foreach (var scope in model.Registrations.Scopes.Values.OrderBy(scope => scope.Name, StringComparer.Ordinal))
        {
            if (IsOpen(scope.Data) is { } open) yield return open;
            if (Also(scope.Data) is { } also) yield return also;
        }
    }

    /// <summary>The handler does not use these rights, so nothing else in the registration shows who is refused.</summary>
    private static string? Also(DataRules data) =>
        (data.Also & ~data.Named) is not Privilege.None and var also ? $"{data.Label} also requires {also} on the row of '{data.Table}'. The handler gets no right from it." : null;

    private static string? IsOpen(DataRules data) =>
        data.Table is not null && OpensEveryRow(data.Rule) ? $"{data.Label} opens every row of '{data.Table}' to everybody who passes {data.Rule}." : null;

    private static bool OpensEveryRow(Rule rule) => rule switch
    {
        SignedInRule or RolesRule => true,
        AllRule all => all.Parts.All(OpensEveryRow),
        AnyRule any => any.Parts.Any(OpensEveryRow),
        _ => false,
    };
}
