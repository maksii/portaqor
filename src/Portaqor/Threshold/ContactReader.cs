using Portaqor.Configuration;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// Reads state, parent account, web roles and mapped users with their security roles of up to 400 contacts of one environment with one request.
/// </summary>
internal sealed class ContactReader(IApplicationConnection dataverse)
{
    /// <summary>
    /// Contacts in one request. Their IDs make the longest query about 25 KB, of the 64 KB that Dataverse takes in a batch, and the role links of
    /// contacts with up to 12 roles on average fit on one page of 5,000 rows. More roles cost a further request, and lose nothing.
    /// </summary>
    public const int Most = 400;

    private const int UserManagedBySystem = 1;

    /// <remarks><c>storage</c>: How each of the sites stores the links of its roles.</remarks>
    public async Task<IReadOnlyDictionary<ContactKey, ContactFacts>> ReadAsync(
        EnvironmentRuntime environment, IReadOnlyCollection<ContactKey> keys, Func<SiteRuntime, SiteStorage> storage, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var contacts = Ids(keys);
        var sites = keys.GroupBy(key => key.Site).Select(group => (Site: group.Key, Contacts: Ids(group))).ToList();
        var queries = new List<FetchQuery>
        {
            FetchQuery.From("contact").Select("contactid", "parentcustomerid").Where("contactid", Comparison.In, contacts).Where("statecode", Comparison.Equal, 0),
        };
        queries.AddRange(sites.Select(site => RoleLinks(site.Site, storage(site.Site), site.Contacts)));
        var mapped = Ids(keys.Where(key => key.Site.Model is PermissionModel.Enhanced));
        if (mapped.Length > 0) queries.Add(Mappings(mapped));

        var answers = await dataverse.QueryManyAsync(environment, queries, purpose, cancellationToken);
        // By the ID in the row and never by position. A contact that is not in the answer is not active.
        var active = answers[0].ToDictionary(row => row.Id, row => row.Get<RowReference?>("parentcustomerid") is { Table: "account" } parent ? parent.Id : (Guid?)null);
        var users = mapped.Length == 0 ? null : Users(answers[^1]);
        var result = new Dictionary<ContactKey, ContactFacts>(keys.Count);
        for (var i = 0; i < sites.Count; i++)
        {
            var site = sites[i].Site;
            var column = storage(site) is SiteStorage.Enhanced ? "powerpagecomponentid" : "adx_webroleid";
            var roles = answers[i + 1].ToLookup(row => row.Get<Guid>("contactid"), row => row.Get<Guid>(column));
            foreach (var contact in sites[i].Contacts.Cast<Guid>())
            {
                result[new ContactKey(site, contact)] = !active.TryGetValue(contact, out var parent) ? ContactFacts.Inactive : new ContactFacts
                {
                    IsActive = true,
                    ParentAccount = parent,
                    AssignedRoles = [.. roles[contact].Distinct()],
                    Mappings = site.Model is PermissionModel.Enhanced ? [.. users![contact]] : [],
                };
            }
        }

        return result;
    }

    private static object[] Ids(IEnumerable<ContactKey> keys) => [.. keys.Select(key => key.ContactId).Distinct().Select(id => (object)id)];

    // From the link table: a query that starts at the contact loses rows between two pages.
    private static FetchQuery RoleLinks(SiteRuntime site, SiteStorage storage, object[] contacts) => (storage is SiteStorage.Enhanced
        ? FetchQuery.Parse(
            $"""
            <fetch><entity name="powerpagecomponent_mspp_webrole_contact"><attribute name="contactid"/><attribute name="powerpagecomponentid"/>
              <link-entity name="powerpagecomponent" from="powerpagecomponentid" to="powerpagecomponentid" link-type="inner" alias="r">
                <filter><condition attribute="powerpagesiteid" operator="eq" value="{site.WebsiteId}"/></filter>
              </link-entity></entity></fetch>
            """)
        : FetchQuery.Parse(
            $"""
            <fetch><entity name="adx_webrole_contact"><attribute name="contactid"/><attribute name="adx_webroleid"/>
              <link-entity name="adx_webrole" from="adx_webroleid" to="adx_webroleid" link-type="inner" alias="r">
                <filter><condition attribute="adx_websiteid" operator="eq" value="{site.WebsiteId}"/></filter>
              </link-entity></entity></fetch>
            """)).Where("contactid", Comparison.In, contacts);

    // Outer joins: a mapping without a user must still count, because a second mapping makes the first one ambiguous. The second one finds the other
    // contacts of the same user, the third one the security roles of the user. A mapping comes back once for each combination.
    private static FetchQuery Mappings(object[] contacts) => FetchQuery.Parse(
        $"""
        <fetch><entity name="powerpagesusermapping"><attribute name="contact"/><attribute name="systemuser"/><attribute name="siteid"/>
          <link-entity name="systemuser" from="systemuserid" to="systemuser" link-type="outer" alias="u">
            <attribute name="isdisabled"/><attribute name="systemmanagedusertype"/>
          </link-entity>
          <link-entity name="powerpagesusermapping" from="systemuser" to="systemuser" link-type="outer" alias="o"><attribute name="contact"/></link-entity>
          <link-entity name="systemuserroles" from="systemuserid" to="systemuser" link-type="outer" alias="r"><attribute name="roleid"/></link-entity>
        </entity></fetch>
        """).Where("statecode", Comparison.Equal, 0).Where("contact", Comparison.In, contacts);

    private static ILookup<Guid, UserMapping> Users(IReadOnlyList<Row> mappings)
    {
        return mappings.GroupBy(row => row.Id).Select(group =>
        {
            var row = group.First();
            var contact = row.Get<Guid>("contact");
            return (Contact: contact, Mapping: new UserMapping(
                row.Get<Guid?>("siteid"),
                row.Get<Guid?>("systemuser"),
                row.Values.GetValueOrDefault("u.isdisabled") is false && row.Values.GetValueOrDefault("u.systemmanagedusertype") is UserManagedBySystem)
            {
                IsShared = group.Any(other => Id(other.Values.GetValueOrDefault("o.contact")) is { } linked && linked != contact),
                SecurityRoles = [.. group.Select(other => Id(other.Values.GetValueOrDefault("r.roleid"))).OfType<Guid>().Distinct()],
            });
        }).ToLookup(entry => entry.Contact, entry => entry.Mapping);

        static Guid? Id(object? value) => value switch { RowReference reference => reference.Id, Guid id => id, _ => null };
    }
}
