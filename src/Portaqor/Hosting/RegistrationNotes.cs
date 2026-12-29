using Portaqor.Definitions;

namespace Portaqor.Hosting;

/// <summary>What reviewers and operators should know about the registrations: allowed, but open.</summary>
internal static class RegistrationNotes
{
    public static IEnumerable<string> Of(PortaqorModel model)
    {
        if (model.Registrations.Disabled is { Count: > 0 } disabled) yield return $"Portaqor:Disabled switches off: {string.Join(", ", disabled)}.";
        foreach (var note in Calls(model.Registrations)) yield return note;

        if (model.Registrations.ContactCards is { } cards)
            yield return $"Every handler can read {string.Join(", ", cards.Columns.Order(StringComparer.Ordinal))} of every contact with Contacts.DescribeAsync. Each one decides what a caller may see.";

        // One line for all: most hosts want this, but whoever is responsible for personal data has to know it.
        foreach (var stored in model.Registrations.Operations.Values.Where(operation => operation.StoresResult)
            .GroupBy(operation => operation.ResultLifetime ?? model.Settings.Retention.RequestKeys).OrderBy(group => group.Key))
            yield return $"PostgreSQL keeps the results of these operations for {stored.Key}, for repeated calls: {string.Join(", ", stored.Select(operation => operation.Name).Order(StringComparer.Ordinal))}. Add DiscardResult where a result has personal data.";

        if (model.Registrations.Jobs.Values.Where(job => job.Discards is null).Select(job => job.Name).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } kept)
            yield return $"PostgreSQL keeps the input and result of these jobs for {model.Settings.Retention.Jobs} after they end: {string.Join(", ", kept)}. Add DiscardData where they have personal data.";

        // A live scope sends the events and messages of a row to everybody who passes its rule.
        foreach (var data in model.Registrations.Scopes.Values.OrderBy(scope => scope.Name, StringComparer.Ordinal).Select(scope => scope.Data))
        {
            if (IsOpen(data) is { } open) yield return open;
            if (Also(data) is { } also) yield return also;
        }
    }

    private static IEnumerable<string> Calls(Registrations registrations)
    {
        foreach (var call in registrations.Calls.OrderBy(call => call.Label, StringComparer.Ordinal))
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
    }

    /// <summary>The handler does not use these rights, so nothing else in the registration shows who is refused.</summary>
    private static string? Also(DataRules data)
    {
        var also = data.Also & ~data.Named;
        if (also is Privilege.None) return null;
        var bypass = PassWithout(data.Rule) is { } open ? $" Whoever passes {open} needs no such right." : "";
        return $"{data.Label} also requires {also} on the row of '{data.Table}'. The handler gets no right from it.{bypass}";
    }

    /// <summary>A part of "any" that is the same for every privilege.</summary>
    private static Rule? PassWithout(Rule rule) => rule switch
    {
        AnyRule any => any.Parts.FirstOrDefault(part => !part.AsksForPrivileges) ?? any.Parts.Select(PassWithout).FirstOrDefault(part => part is not null),
        // All parts of "all" must be open.
        AllRule all => all.Parts.Select(part => part.AsksForPrivileges ? PassWithout(part) : part).ToList() is var parts && parts.All(part => part is not null) ? all : null,
        _ => null,
    };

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
