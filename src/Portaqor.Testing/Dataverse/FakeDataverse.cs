using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;

namespace Portaqor.Testing;

/// <summary>
/// One Dataverse organization in this process: an HTTP server on 127.0.0.1 with rows in memory that answers the Web API as documented
/// by Microsoft and observed on Mirage. It counts requests and can fail on demand.
/// <para>Set tables, rows, people and sites up at any time, also while requests run. Every change is visible to the next request.</para>
/// </summary>
public sealed partial class FakeDataverse : IAsyncDisposable
{
    private readonly Dictionary<string, TableModel> _tables = new(StringComparer.Ordinal);
    // The request log resolves the set before taking the store lock, even while a test adds tables.
    private readonly ConcurrentDictionary<string, TableModel> _sets = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, SecurityRole> _roles = [];
    private readonly List<DataverseApplication> _applications = [];
    private readonly List<PowerPagesSite> _sites = [];
    private readonly ConcurrentDictionary<string, DataverseApplication> _tokens = new(StringComparer.Ordinal);

    /// <summary>Creates an organization with Microsoft's standard tables and one application, <c>app</c>, that may do everything.</summary>
    /// <param name="name">Unique name. IDs of the organization and its users are derived from it.</param>
    public FakeDataverse(string name = "fake")
    {
        Name = name;
        OrganizationId = StableId.For($"organization/{name}");
        TenantId = StableId.For($"tenant/{name}");
        BusinessUnitId = StableId.For($"businessunit/{name}");
        SystemUserId = StableId.For($"system/{name}");
        Engine = new Engine(this);
        StandardTables.Add(this);
        Add("businessunit", BusinessUnitId, new { name });
        Add("systemuser", SystemUserId, new { fullname = "SYSTEM" });
        // A real organization always has a value here. 5 MB is Microsoft's default.
        Add("organization", OrganizationId, new { name, maxuploadfilesize = 5_242_880, blockedattachments = "ade;bat;cmd;exe;js;msi;ps1;vbs", expirechangetrackingindays = 30 });
        Administrator = AddRole("System Administrator", everything: true);
        Link("systemuserroles_association", SystemUserId, Administrator.Id);
        Application("app", Administrator);
    }

    /// <summary>Unique name of the organization.</summary>
    public string Name { get; }

    /// <summary>ID that <c>WhoAmI</c> returns as organization.</summary>
    public Guid OrganizationId { get; set; }

    /// <summary>ID of the invented Entra tenant.</summary>
    public Guid TenantId { get; }

    /// <summary>ID of the only business unit.</summary>
    public Guid BusinessUnitId { get; }

    /// <summary>The user that owns rows added by a test.</summary>
    public Guid SystemUserId { get; }

    /// <summary>The role that may do everything.</summary>
    public SecurityRole Administrator { get; }

    /// <summary>All tables by logical name.</summary>
    public IReadOnlyDictionary<string, TableModel> Tables => _tables;

    /// <summary>All applications that can sign in.</summary>
    public IReadOnlyList<DataverseApplication> Applications => _applications;

    /// <summary>Every request since the start or the last <see cref="RequestLog.Clear"/>.</summary>
    public RequestLog Requests { get; } = new();

    /// <summary>Failures to produce.</summary>
    public FaultPlan Faults { get; } = new();

    /// <summary>Limits of the service. A test can lower them.</summary>
    public ServiceLimits Limits { get; } = new();

    /// <summary>Clock of the server, for <c>createdon</c> and relative dates in conditions.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>False makes every connection end without an answer, as when the service cannot be reached.</summary>
    public bool Available { get; set; } = true;

    internal Store Store { get; } = new();
    internal Engine Engine { get; }
    internal List<OneToMany> OneToManyList { get; } = [];
    internal List<ManyToMany> ManyToManyList { get; } = [];
    internal Dictionary<string, Func<JsonObject, JsonObject?>> Actions { get; } = new(StringComparer.Ordinal);
    internal string TrackingEpoch { get; private set; } = "12/01/2026 00:00:00";

    // ------------------------------------------------------------------------------------------------ tables

    internal TableModel? TableForSet(string name) => _sets.GetValueOrDefault(name);

    /// <summary>Adds a table with the columns that every Dataverse table has.</summary>
    /// <param name="schemaName">Schema name, such as <c>smp_Case</c>. The logical name is the same in lower case.</param>
    /// <param name="configure">Adds the columns.</param>
    /// <param name="set">Entity set name. Default: the logical name with an <c>s</c>.</param>
    /// <param name="name">Schema name of the column that names a row. It is created too.</param>
    /// <param name="organizationOwned">True when rows have no owner.</param>
    /// <param name="id">Schema name of the primary key. Default: the table name with <c>Id</c>.</param>
    /// <param name="nameLength">Longest text of the name column.</param>
    public TableModel Table(string schemaName, Action<TableModel> configure, string? set = null, string? name = null, bool organizationOwned = false,
        string? id = null, int nameLength = 200)
    {
        lock (Store.Gate)
        {
            var table = new TableModel(this, schemaName) { UserOwned = !organizationOwned };
            _tables.Add(table.Name, table);
            if (set is not null) table.SetName = set;
            _sets.TryAdd(table.SetName, table);
            if (id is not null) table.Id = id.ToLowerInvariant();
            table.With(id ?? schemaName + "Id", ColumnType.Guid);
            if (name is not null)
            {
                table.PrimaryName = name.ToLowerInvariant();
                table.Text(name, nameLength);
            }
            configure(table);
            StandardTables.AddCommonColumns(table, organizationOwned);
            return table;
        }
    }

    /// <summary>Adds a many-to-many relationship and its intersect table.</summary>
    /// <param name="schemaName">Schema name. It is also the navigation property on both sides.</param>
    /// <param name="first">Logical name of the first table.</param>
    /// <param name="second">Logical name of the second table.</param>
    /// <param name="intersect">Logical name of the intersect table. Default: the relationship name in lower case.</param>
    /// <param name="set">Entity set of the intersect table. Default: its name with <c>set</c>.</param>
    public ManyToMany ManyToMany(string schemaName, string first, string second, string? intersect = null, string? set = null)
    {
        lock (Store.Gate)
        {
            var name = intersect ?? schemaName.ToLowerInvariant();
            var (firstColumn, secondColumn) = first == second
                ? (_tables[first].Id + "one", _tables[second].Id + "two") : (_tables[first].Id, _tables[second].Id);
            var table = new TableModel(this, name) { IsIntersect = true, SetName = set ?? name + "set" };
            table.With(name + "Id", ColumnType.Guid).Guid(firstColumn).Guid(secondColumn).BigInt("VersionNumber");
            _tables.Add(name, table);
            _sets.TryAdd(table.SetName, table);
            var relationship = new ManyToMany(schemaName, first, second, name, firstColumn, secondColumn);
            ManyToManyList.Add(relationship);
            return relationship;
        }
    }

    /// <summary>Adds an unbound action or custom API. The function gets the request body; its result becomes the answer, null gives 204.</summary>
    public void Action(string name, Func<JsonObject, JsonObject?> run) => Actions[name] = run;

    // ------------------------------------------------------------------------------------------------ rows

    /// <summary>Adds a row with a new ID.</summary>
    public Guid Add(string table, object values) => Add(table, Guid.CreateVersion7(), values);

    /// <summary>Adds a row without any check. <paramref name="values"/> is an anonymous object or a dictionary with logical names; a lookup is a
    /// <see cref="Guid"/>, or a <see cref="Reference"/> when it can point to several tables.</summary>
    public Guid Add(string table, Guid id, object values)
    {
        lock (Store.Gate)
        {
            if (Store.Find(table, id) is not null) throw new ArgumentException($"{table} {id} exists already.");
            Engine.Write(_tables[table], id, Convert(_tables[table], values), SystemUserId, null);
            return id;
        }
    }

    /// <summary>Changes columns of a row without any check.</summary>
    public void Update(string table, Guid id, object values)
    {
        lock (Store.Gate)
        {
            if (Store.Find(table, id) is null) throw new ArgumentException($"There is no {table} {id}.");
            Engine.Write(_tables[table], id, Convert(_tables[table], values), SystemUserId, null);
        }
    }

    /// <summary>Deletes a row and applies the cascade rules.</summary>
    public void Delete(string table, Guid id)
    {
        lock (Store.Gate) Engine.Remove(Store.Find(table, id) ?? throw new ArgumentException($"There is no {table} {id}."));
    }

    /// <summary>One row as it is now, or null.</summary>
    public DataverseRow? Find(string table, Guid id)
    {
        lock (Store.Gate) return Store.Find(table, id);
    }

    /// <summary>All rows of a table as they are now.</summary>
    public IReadOnlyList<DataverseRow> Rows(string table)
    {
        lock (Store.Gate) return [.. Store.All(table)];
    }

    /// <summary>Links two rows through a many-to-many relationship. The order of the IDs is that of the relationship.</summary>
    public void Link(string relationship, Guid first, Guid second)
    {
        lock (Store.Gate) Engine.Associate(ManyToManyList.Single(r => r.SchemaName == relationship), first, second, SystemUserId);
    }

    /// <summary>Removes such a link.</summary>
    public void Unlink(string relationship, Guid first, Guid second)
    {
        lock (Store.Gate) Engine.Disassociate(ManyToManyList.Single(r => r.SchemaName == relationship), first, second, SystemUserId);
    }

    /// <summary>Makes every change tracking token that was given out so far useless, as after 30 days or a restore.</summary>
    public void ExpireChangeTracking()
    {
        lock (Store.Gate) TrackingEpoch = Time.GetUtcNow().ToString("MM/dd/yyyy HH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, object?> Convert(TableModel table, object values)
    {
        var pairs = values as IEnumerable<KeyValuePair<string, object?>>
            ?? values.GetType().GetProperties().Select(p => KeyValuePair.Create(p.Name, p.GetValue(values)));
        return pairs.ToDictionary(p => p.Key, p =>
            Values.FromClr(table.Find(p.Key) ?? throw new ArgumentException($"{table.Name} has no column '{p.Key}'."), p.Value), StringComparer.Ordinal);
    }

    // ------------------------------------------------------------------------------------------------ people

    /// <summary>Adds a security role. It allows nothing until rights are granted.</summary>
    public SecurityRole AddRole(string name, Guid? id = null) => AddRole(name, false, id);

    /// <summary>A security role by name.</summary>
    public SecurityRole Role(string name)
    {
        lock (Store.Gate) return _roles.Values.Single(role => role.Name == name);
    }

    /// <summary>Adds an application that can sign in. Without a role it may do nothing.</summary>
    public DataverseApplication Application(string name, params SecurityRole[] roles) => Application(name, StableId.For($"client/{Name}/{name}"), roles);

    /// <summary>Adds an application with a given client ID.</summary>
    public DataverseApplication Application(string name, Guid clientId, params SecurityRole[] roles)
    {
        lock (Store.Gate)
        {
            var application = new DataverseApplication(name, clientId, StableId.For($"application/{Name}/{name}"));
            _applications.Add(application);
            Add("systemuser", application.UserId, new { fullname = name, applicationid = clientId, isdisabled = false, systemmanagedusertype = 0, accessmode = 4 });
            foreach (var role in roles) Link("systemuserroles_association", application.UserId, role.Id);
            return application;
        }
    }

    /// <summary>Adds a contact who can sign in to the portals, with one mapped user for each site using enhanced authorization.
    /// To make a contact without mappings, use <see cref="Add(string, object)"/> on the contact table.</summary>
    /// <param name="name">Full name. What comes after the last space is the last name.</param>
    /// <param name="role">Name of a web role that the contact gets on every site that has it.</param>
    /// <param name="values">More columns of the row, as in <see cref="Add(string, object)"/>.</param>
    public Guid Contact(string name, string? role = null, object? values = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (Store.Gate)
        {
            var holders = role is null ? [] : _sites.Select(site => (Site: site, Id: site.RoleId(role))).Where(entry => entry.Id is not null).ToList();
            if (role is not null && holders.Count == 0)
                throw new ArgumentException($"No site has the web role '{role}'. There are: {string.Join(", ", _sites.SelectMany(site => site.Roles().Keys).Distinct())}.", nameof(role));
            var last = name.LastIndexOf(' ');
            var row = new Dictionary<string, object?> { ["fullname"] = name, ["lastname"] = name[(last + 1)..] };
            if (last > 0) row["firstname"] = name[..last];
            foreach (var property in values?.GetType().GetProperties() ?? []) row[property.Name] = property.GetValue(values);
            var id = Add("contact", row);
            foreach (var (site, known) in holders) site.Assign(id, known!.Value);
            foreach (var site in _sites)
                if (site.Model == DataModel.Enhanced && Store.Find("powerpagesite", site.WebsiteId)?["enhancedauthorization"] is 3) site.MapUser(id);
            return id;
        }
    }

    /// <summary>Adds an ordinary staff user, who has an Entra object ID.</summary>
    public Guid User(string fullName, Guid objectId, params SecurityRole[] roles)
    {
        lock (Store.Gate)
        {
            var id = Add("systemuser", StableId.For($"user/{Name}/{objectId}"), new
            {
                fullname = fullName, azureactivedirectoryobjectid = objectId, isdisabled = false, systemmanagedusertype = 0, accessmode = 0,
            });
            foreach (var role in roles) Link("systemuserroles_association", id, role.Id);
            return id;
        }
    }

    /// <summary>Adds a team with members. Its roles count for every member.</summary>
    public Guid Team(string name, IEnumerable<Guid> members, params SecurityRole[] roles)
    {
        lock (Store.Gate)
        {
            var id = Add("team", new { name, teamtype = 0, isdefault = false });
            foreach (var role in roles) Link("teamroles_association", id, role.Id);
            foreach (var member in members) Link("teammembership_association", id, member);
            return id;
        }
    }

    private SecurityRole AddRole(string name, bool everything, Guid? id = null)
    {
        lock (Store.Gate)
        {
            var role = new SecurityRole(this, id ?? StableId.For($"role/{Name}/{name}"), name, everything);
            _roles.Add(role.Id, role);
            Add("role", role.Id, new { name, businessunitid = BusinessUnitId, parentrootroleid = role.Id });
            return role;
        }
    }

    internal IEnumerable<Guid> RoleIdsOf(Guid user)
    {
        var direct = Store.Where(_tables["systemuserroles"], "systemuserid", user).Select(r => (Guid)r["roleid"]!);
        var teams = Store.Where(_tables["teammembership"], "systemuserid", user)
            .SelectMany(m => Store.Where(_tables["teamroles"], "teamid", (Guid)m["teamid"]!)).Select(r => (Guid)r["roleid"]!);
        return direct.Concat(teams).Distinct();
    }

    internal IEnumerable<string> RolePrivilegesOf(Guid role) => _roles.TryGetValue(role, out var found) ? found.Privileges : [];

    internal IEnumerable<SecurityRole> RolesOf(Guid user) => RoleIdsOf(user).Where(_roles.ContainsKey).Select(id => _roles[id]);

    // ------------------------------------------------------------------------------------------------ sites

    /// <summary>Adds a Power Pages site as rows of its data model.</summary>
    /// <param name="name">Name of the site.</param>
    /// <param name="model">How roles and permissions are stored.</param>
    /// <param name="websiteId">ID of the website row.</param>
    /// <param name="enhancedAuthorization">Column <c>enhancedauthorization</c>: null, 0 off, 1 migrating, 2 failed, 3 on.</param>
    public PowerPagesSite Site(string name, DataModel model, Guid? websiteId = null, int? enhancedAuthorization = 0)
    {
        lock (Store.Gate)
        {
            var site = new PowerPagesSite(this, name, model, websiteId ?? StableId.For($"site/{Name}/{name}"), enhancedAuthorization);
            _sites.Add(site);
            return site;
        }
    }

    /// <summary>By generated security role.</summary>
    internal Dictionary<Guid, List<PortalPrivilege>> PortalPrivileges { get; } = [];

    /// <summary>What the portals have to generate since the last change.</summary>
    internal void Generate()
    {
        lock (Store.Gate)
            foreach (var site in _sites) site.Generate();
    }

    // ------------------------------------------------------------------------------------------------ server

    private WebApplication? _server;

    /// <summary>Address of the organization, without a slash at the end.</summary>
    public Uri Url { get; private set; } = new("http://127.0.0.1:0");

    /// <summary>Address of the Web API, with a slash at the end.</summary>
    public Uri Api => new(Url, "/api/data/v9.2/");

    /// <summary>Address that gives tokens like the managed identity endpoint of Azure: <c>?resource=…&amp;client_id=…</c> with the header <c>Metadata: true</c>.</summary>
    public Uri ManagedIdentity => new(Url, "/metadata/identity/oauth2/token");

    /// <summary>Starts the server on a free port.</summary>
    public async Task<FakeDataverse> StartAsync()
    {
        _server = Server.Build(this, new IPEndPoint(IPAddress.Loopback, 0), null);
        await _server.StartAsync();
        Url = new Uri(_server.Urls.Single());
        return this;
    }

    /// <summary>Starts the server with TLS on a network address, for clients on other machines or containers.</summary>
    /// <param name="listen">Where it listens.</param>
    /// <param name="url">The address that clients use, without a path. It is <see cref="Url"/>, and next links name it.</param>
    /// <param name="certificate">The server certificate with its private key.</param>
    public async Task<FakeDataverse> StartAsync(IPEndPoint listen, Uri url, X509Certificate2 certificate)
    {
        _server = Server.Build(this, listen, certificate);
        await _server.StartAsync();
        Url = url;
        return this;
    }

    /// <summary>Time that every request of the Web API takes before the work, as the round trip to the service does. Zero by default.</summary>
    public TimeSpan Latency { get; set; }

    /// <summary>
    /// A <c>GET</c> that was answered once is answered again with the same bytes after <see cref="Latency"/>, without the engine, its lock or the
    /// request log. For load tests only: no write is seen by a repeated read.
    /// </summary>
    public bool RepeatReads { get; set; }

    /// <summary>A new token of an application. It works until <see cref="RevokeTokens"/>.</summary>
    public string Token(string application = "app")
    {
        var token = $"fake.{Guid.NewGuid():N}";
        _tokens[token] = _applications.Single(a => a.Name == application);
        return token;
    }

    /// <summary>Makes all tokens invalid, as when they expire.</summary>
    public void RevokeTokens() => _tokens.Clear();

    /// <summary>A client that signs in as an application and sends the usual headers.</summary>
    public HttpClient Client(string application = "app") => new(new TokenHandler(this, application)) { BaseAddress = Api };

    internal DataverseApplication? ApplicationOf(string token) => _tokens.GetValueOrDefault(token);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        _sender.Dispose();
    }

    private sealed class TokenHandler(FakeDataverse dataverse, string application) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Authorization = new("Bearer", dataverse.Token(application));
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>Limits of the Web API.</summary>
public sealed class ServiceLimits
{
    /// <summary>Requests of one application within five minutes. More give 429.</summary>
    public int RequestsPerFiveMinutes { get; set; } = 6000;

    /// <summary>Simultaneous requests of one application. More give 429.</summary>
    public int ConcurrentRequests { get; set; } = 52;

    /// <summary>The number of parallel requests that every answer recommends in <c>x-ms-dop-hint</c>.</summary>
    public int RecommendedRequests { get; set; } = 4;

    /// <summary>Longest full address of a request. Mirage refused 31,645 characters and more.</summary>
    public int AddressLength { get; set; } = 31_644;

    /// <summary>Longest address of one part of a batch.</summary>
    public int BatchAddressLength { get; set; } = 65_519;

    /// <summary>Most joins in a query, those inside filters included.</summary>
    public int Links { get; set; } = 15;

    /// <summary>Most conditions and joins together.</summary>
    public int Conditions { get; set; } = 500;

    /// <summary>Most rows on one page.</summary>
    public int PageSize { get; set; } = 5000;
}
