using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Threshold;

/// <summary>
/// The permissions of each portal and all registrations that use them, before the first call. What an administrator of a portal has to repair becomes a
/// notice, and only the rules that need it refuse; what a developer has to repair stops the start.
/// </summary>
internal sealed class PermissionCheck(AccessFacts facts, RegistrationReview review, NestedLinkProbe probe, Tether.IApplicationConnection dataverse) : IEnvironmentCheck
{
    public int Order => 50;

    public async Task CheckAsync(StartupReport report, EnvironmentRuntime environment, CancellationToken cancellationToken)
    {
        await probe.RunAsync(environment, cancellationToken);
        var isReadable = true;
        foreach (var site in environment.Sites)
        {
            try
            {
                await facts.SiteAsync(site, TimeSpan.Zero, DataversePurpose.Pages, cancellationToken);
            }
            catch (Exception exception) when (CallerReader.IsRefusal(exception))
            {
                report.Error($"The permissions of the site '{site.Name}' cannot be read: {exception.Message}");
                isReadable = false;
                continue;
            }

            try
            {
                // Nobody has this ID. It shows whether contacts, their roles and their mapped users can be read at all.
                await facts.ContactAsync(new ContactKey(site, Guid.CreateVersion7()), TimeSpan.Zero, DataversePurpose.Pages, cancellationToken);
            }
            catch (Exception exception) when (CallerReader.IsRefusal(exception))
            {
                report.Warning($"The contacts of the site '{site.Name}' cannot be read, so nobody has access there: {exception.Message}");
            }

            if (site.Model is not PermissionModel.Enhanced) continue;
            try
            {
                await dataverse.QueryAsync(environment, FetchQuery.From("recordfilter").Select("fetchxml").Where("recordfilterid", Comparison.Equal, Guid.CreateVersion7()), DataversePurpose.Pages, cancellationToken);
            }
            catch (Exception exception) when (CallerReader.IsRefusal(exception))
            {
                report.Warning($"The record filters of the site '{site.Name}' cannot be read, so its table permissions refuse: {exception.Message}");
            }
        }

        if (isReadable) await review.WarmAsync(environment, TimeSpan.FromMinutes(1), cancellationToken);
        foreach (var mistake in await review.MistakesAsync(environment, cancellationToken)) report.Error(mistake);
        if (!isReadable) return;
        foreach (var change in await review.AccessChangesAsync(environment, TimeSpan.FromMinutes(1), cancellationToken)) report.Error(change);
        await review.NoteAsync(environment, TimeSpan.FromMinutes(1), cancellationToken);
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
