using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Threshold;

/// <summary>
/// The permissions of each portal and all registrations that use them, before the first call. What an administrator of a portal has to repair becomes a
/// notice, and only the rules that need it refuse; what a developer has to repair stops the start.
/// </summary>
internal sealed class PermissionCheck(AccessFacts facts, RegistrationReview review, NestedLinkProbe probe, Tether.IApplicationConnection dataverse, Tether.ITableCatalog catalog) : IEnvironmentCheck
{
    public int Order => 50;

    public async Task CheckAsync(StartupReport report, EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        // The probe needs contact, and every portal checks both website models before choosing its queries.
        if (environment.Sites.Count > 0) await catalog.WarmAsync(environment, ["contact", "powerpagesite", "adx_website"], cancellationToken);
        await probe.RunAsync(environment, cancellationToken);
        // StartupReport is not made for several writers, so each site only collects.
        var found = await Task.WhenAll(environment.Sites.Select(site => SiteAsync(site, cancellationToken)));
        foreach (var (error, known, warnings) in found)
        {
            if (error is not null) report.Error(error);
            foreach (var warning in known) report.KnownWarning(warning);
            foreach (var warning in warnings) report.Warning(warning);
        }

        // Each site was just read with age zero. Reuse that snapshot for the rest of this check, without
        // asking the background refresher for a shorter interval than the first real callers require.
        var snapshot = TimeSpan.FromHours(1);
        var isReadable = found.All(site => site.Error is null);
        if (isReadable) await review.WarmAsync(environment, snapshot, cancellationToken);
        foreach (var mistake in await review.MistakesAsync(environment, cancellationToken)) report.Error(mistake);
        if (!isReadable) return;
        foreach (var change in await review.AccessChangesAsync(environment, snapshot, cancellationToken)) report.Error(change);
        await review.NoteAsync(environment, snapshot, cancellationToken);
    }

    private async Task<(string? Error, List<string> Known, List<string> Warnings)> SiteAsync(SiteRuntime site, CancellationToken cancellationToken)
    {
        List<string> warnings = [];
        List<string> known = [];
        try
        {
            var model = (await facts.SiteAsync(site, TimeSpan.Zero, DataversePurpose.Pages, cancellationToken)).Value;
            if (model.Refusal is { } reason) known.Add($"The site '{site.Name}': {reason}");
            foreach (var warning in SiteModelReader.ChildRoleWarnings(model)) known.Add($"The site '{site.Name}': {warning}");
        }
        catch (Exception exception) when (CallerReader.IsRefusal(exception))
        {
            return ($"The permissions of the site '{site.Name}' cannot be read: {exception.Message}", known, warnings);
        }

        try
        {
            // Nobody has this ID. It shows whether contacts, their roles and their mapped users can be read at all.
            await facts.ContactAsync(new ContactKey(site, Guid.CreateVersion7()), TimeSpan.Zero, DataversePurpose.Pages, cancellationToken);
        }
        catch (Exception exception) when (CallerReader.IsRefusal(exception))
        {
            warnings.Add($"The contacts of the site '{site.Name}' cannot be read, so nobody has access there: {exception.Message}");
        }

        if (site.Model is not PermissionModel.Enhanced) return (null, known, warnings);
        try
        {
            await dataverse.QueryAsync(site.Environment, FetchQuery.From("recordfilter").Select("fetchxml").Where("recordfilterid", Comparison.Equal, Guid.CreateVersion7()), DataversePurpose.Pages, cancellationToken);
        }
        catch (Exception exception) when (CallerReader.IsRefusal(exception))
        {
            warnings.Add($"The record filters of the site '{site.Name}' cannot be read, so its table permissions refuse: {exception.Message}");
        }

        return (null, known, warnings);
    }
}

/// <summary>
/// Asks an environment whether it accepts a join below a join inside an "or". The question finds no row. Without it every such chain is resolved to
/// IDs first, which is slower and gives the same answers.
/// </summary>
internal sealed class NestedLinkProbe(Tether.IApplicationConnection dataverse, QueryPlanner planner)
{
    public async Task RunAsync(EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        var nobody = Guid.CreateVersion7();
        var question = RowPredicate.AnyOf(
            RowPredicate.Equal("contactid", nobody),
            RowPredicate.Related("account", "accountid", "parentcustomerid", RowPredicate.Related("contact", "contactid", "primarycontactid", RowPredicate.Equal("contactid", nobody))));
        try
        {
            planner.SetNested(environment, await dataverse.FindIdsAsync(environment, "contact", question, 1, DataversePurpose.Pages, cancellationToken) is { Count: 0 });
        }
        catch (Exception exception) when (CallerReader.IsRefusal(exception))
        {
            planner.SetNested(environment, false);
        }
    }
}
