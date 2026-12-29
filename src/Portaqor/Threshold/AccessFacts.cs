using System.Collections.Concurrent;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;
using Portaqor.Storage;
using Portaqor.Tether;

namespace Portaqor.Threshold;

/// <summary>
/// The site models, contacts, role and path grants, and positive record checks used to decide access.
/// Knows which changes invalidate them. Singleton, safe for concurrent use.
/// </summary>
internal sealed class AccessFacts : IDisposable
{
    private readonly IApplicationConnection _dataverse;
    private readonly IChangeSignal _signal;
    private readonly ITableCatalog _catalog;
    private readonly Registrations _registrations;
    private readonly SiteRegistry _registry;
    private readonly PathReader _paths;
    private readonly TimeProvider _time;
    private readonly Throttle _throttle;
    private readonly FactCache<SiteRuntime, SiteModel> _sites;
    private readonly FactCache<ContactKey, ContactFacts> _contacts;
    private readonly FactCache<(EnvironmentRuntime Environment, Guid Role), RoleGrants> _roles;
    private readonly ConcurrentDictionary<(EnvironmentRuntime Environment, string Name), PathFacts> _pathFacts = new();

    public RecordFacts Records { get; }

    public ScopeChanges? Changes { get; }

    private readonly bool _checksRecords;

    public AccessFacts(
        IApplicationConnection dataverse, ITableCatalog catalog, IChangeSignal signal, Registrations registrations, SiteRegistry registry, Notices notices, TimeProvider time)
    {
        _dataverse = dataverse;
        Records = new RecordFacts(dataverse, time);
        if (registrations.Scopes.Values.Any(scope => scope.RecheckEvery is not null)) Changes = new ScopeChanges();
        // A worker can report a change even if the scope itself is registered only on an API instance.
        _checksRecords = registrations.Scopes.Count > 0 || registrations.Callers.Count > 0 || registrations.Calls.Any();
        _signal = signal;
        _catalog = catalog;
        _registrations = registrations;
        _registry = registry;
        _time = time;
        _throttle = new Throttle(time);
        _paths = new PathReader(dataverse, time);
        var siteReader = new SiteModelReader(dataverse, catalog, registrations, notices);
        var contactReader = new ContactReader(dataverse);
        var grantReader = new RoleGrantReader(dataverse);
        _roles = new(time, 1_000_000, grants => grants.Weight, async (keys, purpose, cancellationToken) =>
        {
            var read = await Task.WhenAll(keys.Select(key => grantReader.ReadAsync(key.Environment, key.Role, purpose, cancellationToken)));
            return keys.Zip(read).ToDictionary(entry => entry.First, entry => new Fact<RoleGrants>(entry.Second));
        });
        _sites = new(time, int.MaxValue, _ => 1, async (keys, purpose, cancellationToken) =>
        {
            var site = keys.Single();
            return new Dictionary<SiteRuntime, Fact<SiteModel>> { [site] = new(await siteReader.ReadAsync(site, purpose, cancellationToken)) };
        });
        var batches = new ContactBatches(dataverse, time, async (keys, purpose, cancellationToken) =>
        {
            var storage = new Dictionary<SiteRuntime, SiteStorage>();
            // Only how the site stores its roles, and that never changes. So the age is not important.
            foreach (var site in keys.Select(key => key.Site).Distinct()) storage[site] = (await _sites.GetAsync(site, TimeSpan.FromHours(1), purpose, cancellationToken)).Value.Storage;
            var facts = await contactReader.ReadAsync(keys[0].Site.Environment, keys, site => storage[site], purpose, cancellationToken);
            return facts.ToDictionary(entry => entry.Key, entry => new Fact<ContactFacts>(entry.Value));
        });
        _contacts = new(time, 1_000_000, facts => 5 + facts.AssignedRoles.Count + facts.Mappings.Sum(mapping => 1 + mapping.SecurityRoles.Count), batches.ReadAsync);
    }

    public ValueTask<Known<SiteModel>> SiteAsync(SiteRuntime site, TimeSpan maxAge, DataversePurpose purpose, CancellationToken cancellationToken) =>
        _sites.GetAsync(site, maxAge, purpose, cancellationToken);

    public ValueTask<Known<ContactFacts>> ContactAsync(ContactKey contact, TimeSpan maxAge, DataversePurpose purpose, CancellationToken cancellationToken) =>
        _contacts.GetAsync(contact, maxAge, purpose, cancellationToken);

    /// <summary>One batch for the contacts on a page of viewers, sharing the normal permissions cache.</summary>
    public Task<Dictionary<ContactKey, ContactFacts>> ContactsAsync(ContactKey[] contacts, TimeSpan maxAge, DataversePurpose purpose, CancellationToken cancellationToken) =>
        _contacts.GetManyAsync(contacts, ContactReader.Most, maxAge, purpose, cancellationToken);

    /// <summary>The privileges and record filters of a generated security role.</summary>
    public ValueTask<Known<RoleGrants>> RoleAsync(EnvironmentRuntime environment, Guid role, TimeSpan maxAge, DataversePurpose purpose, CancellationToken cancellationToken) =>
        _roles.GetAsync((environment, role), maxAge, purpose, cancellationToken);

    /// <summary>What the levels that are read first give the contact. Only for a path that has such levels on this site.</summary>
    public ValueTask<Known<PathGrants>> GrantsAsync(AccessPath path, ContactKey contact, TimeSpan maxAge, DataversePurpose purpose, CancellationToken cancellationToken) =>
        _pathFacts[(contact.Site.Environment, path.Name)].Grants.GetAsync(contact, maxAge, purpose, cancellationToken);

    /// <summary>The row and all rows below it in the hierarchy of its table, as they are now. Null when there are too many.</summary>
    public async ValueTask<IReadOnlyList<Guid>?> BelowAsync(Caller caller, string table, Guid id, CancellationToken cancellationToken) =>
        await _dataverse.FindWithDescendantsAsync(caller.Environment, table, [id], PathReader.MostIds, caller.Purpose, cancellationToken);

    /// <summary>The path, checked against the metadata of the environment. Null with the reasons when it cannot work there.</summary>
    public async ValueTask<(AccessPath? Path, IReadOnlyList<string> Problems)> PathAsync(EnvironmentRuntime environment, string name, CancellationToken cancellationToken)
    {
        if (_pathFacts.TryGetValue((environment, name), out var known)) return (known.Path, []);
        if (!_registrations.AccessPaths.TryGetValue(name, out var settings)) return (null, [$"The access path '{name}' is not configured."]);
        var problems = new List<string>();
        if (await AccessPathCompiler.CompileAsync(_catalog, environment, settings, problems, cancellationToken) is not { } path) return (null, problems);
        var facts = _pathFacts.GetOrAdd((environment, name), _ => new PathFacts(path, environment, new(_time, 1_000_000, grants => 5 + grants.Count, async (keys, purpose, token) =>
        {
            var key = keys.Single();
            return new Dictionary<ContactKey, Fact<PathGrants>>
            {
                [key] = await _paths.ReadAsync(path, path.LevelsReadFirst(), environment, key.ContactId, purpose, token),
            };
        })));
        return (facts.Path, []);
    }

    // ------------------------------------------------------------------------------------------------ refresh

    public List<(ContactKey Key, TimeSpan Left)> ActiveContacts() => _contacts.Active();

    public Task RefreshContactsAsync(IReadOnlyList<ContactKey> contacts, CancellationToken cancellationToken) => _contacts.RefreshAsync(contacts, cancellationToken);

    public List<(SiteRuntime Key, TimeSpan Left)> ActiveSites() => _sites.Active();

    public Task RefreshSiteAsync(SiteRuntime site, CancellationToken cancellationToken) => _sites.RefreshAsync([site], cancellationToken);

    public List<((EnvironmentRuntime Environment, Guid Role) Key, TimeSpan Left)> ActiveRoles() => _roles.Active();

    public Task RefreshRolesAsync(IReadOnlyList<(EnvironmentRuntime Environment, Guid Role)> roles, CancellationToken cancellationToken) => _roles.RefreshAsync(roles, cancellationToken);

    // ------------------------------------------------------------------------------------------------ changes

    /// <summary>Listens to the other instances. After every connect everything is forgotten, because hints from before are lost.</summary>
    public IDisposable Listen() => _signal.Subscribe(Hints.Access, Receive, ClearAll);

    public void ClearContact(EnvironmentRuntime environment, Guid contactId)
    {
        ForgetContact(environment, contactId);
        _signal.Ring($"{Hints.Access}contact/{environment.Name}/{contactId:D}");
    }

    public void ClearSite(SiteRuntime site)
    {
        ForgetSite(site);
        _signal.Ring($"{Hints.Access}site/{site.Environment.Name}/{site.Name}");
    }

    /// <summary>Clears what depends on a change in Dataverse. It must not throw and must not wait.</summary>
    public void Changed(EnvironmentRuntime environment, string table, Guid? id, IReadOnlyCollection<string>? names)
    {
        if (_checksRecords || IsRoleGrant(table))
        {
            ForgetRow(environment, table, id);
            _signal.Ring($"{Hints.Access}row/{environment.Name}/{table}/{id:D}");
        }

        var paths = _pathFacts.Where(entry => entry.Key.Environment == environment).ToList();
        if (table == "contact")
        {
            if (names is null || names.Any(name => name is "parentcustomerid" or "statecode" || IsRoleLink(name) || paths.Any(path => path.Value.StartsWith(name))))
                ClearContacts(environment, id);
        }
        else if (IsPermissionTable(table) || names?.Any(IsRoleLink) == true || (table == "systemuser" && names?.Contains("isdisabled") != false))
        {
            ClearSites(environment);
        }

        foreach (var ((_, name), facts) in paths)
        {
            if (facts.DependsOn(table, names)) ClearPath(environment, name);
        }
    }

    public void ClearAll()
    {
        Records.ClearAll();
        _sites.ClearAll();
        _contacts.ClearAll();
        _roles.ClearAll();
        foreach (var facts in _pathFacts.Values) facts.Grants.ClearAll();
        Changes?.All();
    }

    public void Dispose() => _throttle.Dispose();

    private static bool IsRoleGrant(string table) => table is "recordfilter" or "role" or "roleprivileges";

    private static bool IsPermissionTable(string table) =>
        table is "powerpagecomponent" or "powerpagesite" or "powerpagesusermapping" or "systemuserroles" or "adx_website" or "adx_webrole" or "adx_entitypermission";

    private static bool IsRoleLink(string name) => name is "powerpagecomponent_mspp_webrole_contact" or "adx_webrole_contact" or "adx_entitypermission_webrole" or "systemuserroles_association";

    private void ClearContacts(EnvironmentRuntime environment, Guid? id)
    {
        if (id is { } contact) ClearContact(environment, contact);
        else ClearSites(environment);
    }

    private void ClearSites(EnvironmentRuntime environment)
    {
        foreach (var site in environment.Sites) _throttle.Run($"own/{site.Environment.Name}/{site.Name}", () => ClearSite(site));
    }

    private void ClearPath(EnvironmentRuntime environment, string name) => _throttle.Run($"own/path/{environment.Name}/{name}", () =>
    {
        ForgetPath(environment, name);
        _signal.Ring($"{Hints.Access}path/{environment.Name}/{name}");
    });

    /// <summary>A contact, site, path or record invalidation from another instance.</summary>
    private void Receive(string hint)
    {
        var parts = hint.Split('/');
        if (parts is ["row", var owner, var table, var id] && _registry.FindEnvironment(owner) is { } changed)
        {
            if (id.Length == 0) ForgetRow(changed, table, null);
            else if (Guid.TryParseExact(id, "D", out var row)) ForgetRow(changed, table, row);
            return;
        }

        if (parts is not [var kind, var name, var subject] || _registry.FindEnvironment(name) is not { } environment) return;
        switch (kind)
        {
            case "contact" when Guid.TryParseExact(subject, "D", out var contact):
                ForgetContact(environment, contact);
                break;
            case "site" when _registry.Find(subject) is { } site && site.Environment == environment:
                ForgetSite(site);
                break;
            case "path":
                _throttle.Run($"other/{hint}", () => ForgetPath(environment, subject));
                break;
        }
    }

    private void ForgetRow(EnvironmentRuntime environment, string table, Guid? id)
    {
        if (IsRoleGrant(table))
        {
            // Generated privileges can affect several tables. Invalidate once per environment on the
            // reporting host and every host that received its row hint.
            _roles.ClearWhere(key => key.Environment == environment);
            Records.Clear(environment);
            Changes?.Environment(environment);
            return;
        }

        Records.Clear(environment, table, id);
        Changes?.Row(environment, table, id);
    }

    private void ForgetContact(EnvironmentRuntime environment, Guid contactId)
    {
        foreach (var site in environment.Sites)
        {
            var key = new ContactKey(site, contactId);
            Records.Clear(key);
            _contacts.Clear(key);
            foreach (var ((owner, _), facts) in _pathFacts)
            {
                if (owner == environment) facts.Grants.Clear(key);
            }
            Changes?.Contact(site, contactId);
        }
    }

    private void ForgetSite(SiteRuntime site)
    {
        Records.Clear(site);
        _sites.Clear(site);
        _contacts.ClearWhere(key => key.Site == site);
        _roles.ClearWhere(key => key.Environment == site.Environment);
        foreach (var facts in _pathFacts.Values) facts.Grants.ClearWhere(key => key.Site == site);
        Changes?.Site(site);
    }

    private void ForgetPath(EnvironmentRuntime environment, string name)
    {
        if (!_pathFacts.TryGetValue((environment, name), out var facts)) return;
        facts.Grants.ClearAll();
        ForgetRow(environment, facts.Path.Target.Name, null);
    }

    /// <summary>A path and the grants of the contacts that use it, with everything these grants depend on.</summary>
    private sealed class PathFacts
    {
        private readonly HashSet<string> _tables;
        private readonly HashSet<(string Table, string Column)> _columns;
        private readonly HashSet<string> _relationships;

        public PathFacts(AccessPath path, EnvironmentRuntime environment, FactCache<ContactKey, PathGrants> grants)
        {
            Path = path;
            Grants = grants;
            // Later levels are part of every query and never kept. Otherwise each new row of the target would clear the grants of everybody.
            var kept = path.Levels.Take(environment.Sites.Count == 0 ? 0 : path.LevelsReadFirst()).ToList();
            _tables = [.. kept.Select(level => level.Link.Own.Name)];
            _relationships = [.. kept.Where(level => level.Link.IsManyToMany).Select(level => level.Link.Source.Name)];
            _columns =
            [
                .. kept.Where(level => !level.Link.IsManyToMany).Select(level => level.Link.Source),
                .. from level in kept from condition in level.Where select (level.Link.Own.Name, condition.Column),
                .. from level in kept where level.Hierarchy is not null select (level.Link.Own.Name, level.Hierarchy),
            ];
        }

        public AccessPath Path { get; }

        public FactCache<ContactKey, PathGrants> Grants { get; }

        /// <summary>The path begins with this column of the contact, so it concerns only that contact.</summary>
        public bool StartsWith(string column) => Path.Levels[0].Link.Source == ("contact", column);

        /// <summary>Without names the row was created or deleted.</summary>
        public bool DependsOn(string table, IReadOnlyCollection<string>? names) =>
            names is null ? _tables.Contains(table) : names.Any(name => _relationships.Contains(name) || (_columns.Contains((table, name)) && !(table == "contact" && StartsWith(name))));
    }
}
