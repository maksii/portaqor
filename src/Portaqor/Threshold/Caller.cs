using System.Collections.Frozen;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Threshold;

/// <summary>Who asks, with everything that is known about him on the site of the call. Made once for each decision.</summary>
internal sealed record Caller
{
    /// <summary>The call as rules use it, <see cref="CallState.ForCheck"/>.</summary>
    public required CallState Call { get; init; }

    public required DataversePurpose Purpose { get; init; }

    /// <summary>How old facts may be.</summary>
    public required TimeSpan MaxAge { get; init; }

    /// <summary>Nested scope and job checks obey both registrations, including the calling handler.</summary>
    public TimeSpan RecordAge(DataRules rules)
    {
        var age = rules.RecordAge(MaxAge);
        return Call.Definition?.Data.RecordAge(age) ?? age;
    }

    /// <summary>Only for a signed-in contact.</summary>
    public Guid? ContactId { get; init; }

    /// <summary>Null when the site could not be read, or was not needed.</summary>
    public SiteModel? Model { get; init; }

    public ContactFacts Contact { get; init; } = ContactFacts.Inactive;

    /// <summary>Roles that count on this site.</summary>
    public FrozenSet<Guid> Roles { get; init; } = [];

    public IReadOnlyList<string> RoleNames { get; init; } = [];

    /// <summary>Why every rule refuses: the contact is inactive, does not exist or cannot be read.</summary>
    public string? Refusal { get; init; }

    /// <summary>Why the web roles and permissions of the site are not known.</summary>
    public string? SiteFault { get; init; }

    /// <summary>Age of the oldest fact, for the record of the decision.</summary>
    public TimeSpan Age { get; init; }

    public SiteRuntime Site => Call.Site;

    public EnvironmentRuntime Environment => Call.Site.Environment;

    public bool IsSystem => Call.Originator.Kind is OriginatorKind.System or OriginatorKind.Schedule;

    /// <summary>The portal has its own security model for this site, and it must allow what the table permissions allow.</summary>
    public bool IsEnhanced => Site.Model is PermissionModel.Enhanced;

    /// <summary>What the table permissions decide is sent to Dataverse as the user that the portal made for the contact (<c>ActAs: PortalUser</c>).</summary>
    public bool ActsAsUser => !AsApplication && IsEnhanced && Site.ActAs is ActAs.PortalUser;

    /// <summary>
    /// The question is only what the contact may do, and nothing is sent afterwards. So the stored filters must answer, because Dataverse will not be asked as
    /// the user of the contact.
    /// </summary>
    public bool AsApplication { get; init; }
}

/// <summary>Reads the facts about the caller.</summary>
internal sealed class CallerReader(AccessFacts facts, TimeProvider time)
{
    private static DataversePurpose PurposeOf(CallState call) =>
        call.Kind is CallKind.Job or CallKind.Event or CallKind.CatchUp or CallKind.Webhook or CallKind.Ended ? DataversePurpose.Jobs : DataversePurpose.Pages;

    /// <summary>Verify only the names chosen for this site and scope. No role is inferred from a browser or presence lease.</summary>
    public async Task<IReadOnlyList<string>[]> ViewerRolesAsync(CallState call, Guid[] viewers, IReadOnlyList<string> names, TimeSpan maxAge, CancellationToken token)
    {
        var purpose = PurposeOf(call);
        var site = (await facts.SiteAsync(call.Site, maxAge, purpose, token)).Value;
        ContactKey[] keys = [.. viewers.Select(id => new ContactKey(call.Site, id))];
        var contacts = await facts.ContactsAsync(keys, maxAge, purpose, token);
        var result = new IReadOnlyList<string>[keys.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            var contact = contacts[keys[i]];
            if (!contact.IsActive || site.Refusal is not null)
            {
                result[i] = [];
                continue;
            }

            var roles = site.Resolve(contact).Ids;
            result[i] = [.. names.Where(name => site.HasRole(roles, name))];
        }

        return result;
    }

    public async ValueTask<Caller> ReadAsync(CallState call, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        var purpose = PurposeOf(call);
        Caller WithoutFacts(Guid? id = null) => new() { Call = call, Purpose = purpose, MaxAge = maxAge, ContactId = id };

        if (call.Originator is not { Kind: OriginatorKind.Contact, ContactId: var id }) return WithoutFacts();
        // An empty ID is a mistake of Portaqor and nobody's contact.
        if (id is not { } contactId || contactId == Guid.Empty) return WithoutFacts() with { Refusal = "The contact has no ID." };

        SiteModel model;
        TimeSpan siteAge;
        try
        {
            var known = await facts.SiteAsync(call.Site, maxAge, purpose, cancellationToken);
            (model, siteAge) = (known.Value, time.GetElapsedTime(known.AsOf));
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            // Without the site nobody knows how it stores its contacts' roles, so nothing about the contact can be read either.
            return WithoutFacts(contactId) with { SiteFault = exception.Message, Refusal = $"The site cannot be read: {exception.Message}" };
        }

        try
        {
            var contact = await facts.ContactAsync(new ContactKey(call.Site, contactId), maxAge, purpose, cancellationToken);
            var roles = model.Resolve(contact.Value);
            var age = time.GetElapsedTime(contact.AsOf);
            return new Caller
            {
                Call = call,
                Purpose = purpose,
                MaxAge = maxAge,
                ContactId = contactId,
                Model = model,
                Contact = contact.Value,
                Roles = roles.Ids,
                RoleNames = roles.Names,
                Refusal = contact.Value.IsActive ? null : "The contact is not active or does not exist.",
                Age = age > siteAge ? age : siteAge,
            };
        }
        catch (Exception exception) when (IsRefusal(exception))
        {
            return WithoutFacts(contactId) with { Model = model, Refusal = $"The contact cannot be read: {exception.Message}" };
        }
    }

    /// <summary>
    /// An outage is no answer and goes to the caller, and so does the end of the call. Everything else means that something is missing or has an
    /// unknown form, and that denies.
    /// </summary>
    public static bool IsRefusal(Exception exception) => exception is not (OperationCanceledException or PortaqorException { Code: ErrorCode.Unavailable or ErrorCode.Limited });
}
