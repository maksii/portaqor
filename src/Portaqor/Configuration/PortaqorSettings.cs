using System.Net;

namespace Portaqor.Configuration;

/// <summary>
/// Everything under <c>Portaqor</c>, checked and with defaults. It does not change while the service runs; only
/// <see cref="Secret"/> values do.
/// </summary>
internal sealed record PortaqorSettings
{
    public required IReadOnlyList<EnvironmentSettings> Environments { get; init; }

    public required IReadOnlyList<SiteSettings> Sites { get; init; }

    public required DatabaseSettings Database { get; init; }

    public required LimitSettings Limits { get; init; }

    public required StartupSettings Startup { get; init; }
    public required DiagnosticSettings Diagnostics { get; init; }
    public required RetentionSettings Retention { get; init; }

    public required ProxySettings Proxy { get; init; }

    public required WorkerSettings Workers { get; init; }

    public required LiveSettings Live { get; init; }

    public required FileSettings Files { get; init; }

    public required IReadOnlyDictionary<string, ServiceSettings> Services { get; init; }

    public required IReadOnlyDictionary<string, CallerSettings> Callers { get; init; }

    public required IReadOnlyDictionary<string, WebhookEndpointSettings> WebhookEndpoints { get; init; }

    public required IReadOnlyDictionary<string, AccessPathSettings> AccessPaths { get; init; }

    /// <summary>Null when the section is missing. The staff page then does not start.</summary>
    public required AdminSettings? Admin { get; init; }

    /// <summary>How old a cached decision may be, unless an operation says something else.</summary>
    public required TimeSpan MaxDecisionAge { get; init; }

    /// <summary>Host ceiling for positive record checks, even on a registration with a longer age.</summary>
    public required TimeSpan MaxRecordAge { get; init; }

    /// <summary>After a restore: no job, schedule or outgoing webhook runs until staff release it.</summary>
    public required bool Paused { get; init; }

    /// <summary>Names of operations, jobs and files registrations that this deployment does not offer.</summary>
    public IReadOnlyList<string> Disabled { get; init; } = [];

    public bool HideDevelopmentHints { get; init; }

    /// <summary>Every configured secret, for the redactor.</summary>
    public required IReadOnlyList<Secret> Secrets { get; init; }

    /// <summary>What people should change, but nothing that stops the start: settings that are still written under an old name.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

internal sealed record StartupSettings(bool RequireAllEnvironments, TimeSpan GracePeriod);

internal sealed record DiagnosticSettings(bool OmitNetwork, bool OmitReasons, int MaxDetailHours);

/// <summary>One Dataverse organization.</summary>
/// <param name="Name">Stored with every job, log and audit entry. <c>main</c> in the short form.</param>
/// <param name="Url">Address without a path.</param>
/// <param name="Primary">Where staff roles are read. True for exactly one environment.</param>
internal sealed record EnvironmentSettings(string Name, Uri Url, bool Primary);

/// <summary>The permission model of a portal.</summary>
internal enum PermissionModel
{
    Standard,
    Enhanced,
}

/// <summary>Whose requests reach Dataverse for what the table permissions of a site decide.</summary>
internal enum ActAs
{
    /// <summary>The application's own. With enhanced authorization Portaqor applies the stored record filters itself.</summary>
    Application,

    /// <summary>Those of the user that Power Pages made for the contact. Only with <see cref="PermissionModel.Enhanced"/>.</summary>
    PortalUser,
}

/// <summary>One portal.</summary>
/// <remarks>
/// <c>Path</c>: Key path of its section, for messages.<br/>
/// <c>Issuers</c>: Bare host names, exactly as the portal writes them into the token.<br/>
/// <c>Origins</c>: Scheme, host and port in lower case, without a default port. The first one is the portal's address.
/// </remarks>
internal sealed record SiteSettings(
    string Name,
    string Path,
    string Environment,
    Guid WebsiteId,
    PermissionModel PermissionModel,
    ActAs ActAs,
    IReadOnlyList<string> Issuers,
    IReadOnlyList<string> Origins,
    string ClientId,
    IReadOnlyList<PublicKeySettings> PublicKeys)
{
    /// <summary>Also require a matching role on each child that explicitly lists roles.</summary>
    public bool RequireChildPermissionRoles { get; init; }
}

/// <summary>A pinned key of a portal. Sigil reads the file and reports a wrong one with <paramref name="Path"/>.</summary>
/// <param name="Path">Key path, for messages.</param>
/// <param name="File">PEM file with a certificate or a public key, relative to the content root.</param>
/// <param name="ExpiresOn">End date of a bare key. A certificate has its own.</param>
internal sealed record PublicKeySettings(string Path, string File, DateOnly? ExpiresOn);

/// <param name="Connection">Always <c>ConnectionStrings:Portaqor</c>.</param>
/// <param name="DirectConnection">For LISTEN and the upgrade when <paramref name="Connection"/> leads to a pooler. Can be unset.</param>
/// <param name="AutoUpgrade">Only read in Development.</param>
/// <param name="RequirePrivateLogs">Verify that new connections cannot log bind parameters.</param>
internal sealed record DatabaseSettings(Secret Connection, Secret DirectConnection, bool AutoUpgrade, bool RequirePrivateLogs);

internal sealed record LimitSettings
{
    /// <summary>Largest request without a file.</summary>
    public required int BodyKb { get; init; }

    /// <summary>Time limit of an operation.</summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>Calls of one contact on one instance.</summary>
    public required int PerMinute { get; init; }

    /// <summary>Public calls from one address on one instance, before the shared counter is asked.</summary>
    public required int PublicPerAddressPerMinute { get; init; }

    /// <summary>A refused public call is answered after a multiple of this time.</summary>
    public required TimeSpan FailedPublicCall { get; init; }

    /// <summary>Time for one answer of a custom evaluator or bot check.</summary>
    public required TimeSpan Evaluator { get; init; }

    /// <summary>Share of public calls in the parallel Dataverse calls, in percent.</summary>
    public required int PublicDataversePercent { get; init; }

    /// <summary>Share of public visitors in streams and temporary space, in percent.</summary>
    public required int PublicCapacityPercent { get; init; }
}

internal sealed record RetentionSettings
{
    public required TimeSpan Logs { get; init; }
    public required TimeSpan RefusalCounts { get; init; }
    public required TimeSpan ScheduleRuns { get; init; }
    public required TimeSpan Audit { get; init; }

    public required TimeSpan Jobs { get; init; }

    /// <summary>Denials, failed requests and their log entries.</summary>
    public required TimeSpan Problems { get; init; }

    public required TimeSpan Deliveries { get; init; }

    /// <summary>Keys that detect duplicate events.</summary>
    public required TimeSpan EventKeys { get; init; }

    /// <summary>Keys that detect repeated page requests.</summary>
    public required TimeSpan RequestKeys { get; init; }

    /// <summary>Events for pages.</summary>
    public required TimeSpan StreamEvents { get; init; }

    /// <summary>Active-tab notifications and their per-contact receipts, independent of stream replay.</summary>
    public required TimeSpan Notifications { get; init; }

    public required TimeSpan TemporaryFiles { get; init; }

    /// <summary>How long a visitor's key opens a job after the job has ended.</summary>
    public required TimeSpan VisitorJobKeys { get; init; }
}

/// <summary>Whom Portaqor believes about the client address.</summary>
/// <remarks><c>None</c>: There is no proxy, so forwarded headers are ignored.</remarks>
internal sealed record ProxySettings(bool None, IReadOnlyList<IPNetwork> KnownNetworks, IReadOnlyList<IPAddress> KnownProxies, int ForwardLimit)
{
    /// <summary>Public operations need one or the other.</summary>
    public bool IsStated => None || HasProxy;

    public bool HasProxy => KnownNetworks.Count + KnownProxies.Count > 0;
}

internal sealed record WorkerSettings
{
    /// <summary>Jobs that this instance runs at once. Zero when it only serves pages.</summary>
    public required int Count { get; init; }

    /// <summary>This instance answers HTTP calls.</summary>
    public required bool Api { get; init; }

    /// <summary>This instance runs jobs, schedules and webhooks.</summary>
    public required bool Worker { get; init; }

    public required int RunningPerContact { get; init; }

    /// <summary>Null: 75% of all living slots, or no limit with a single site.</summary>
    public required int? RunningPerSite { get; init; }

    public required int RunningPublicPerSite { get; init; }

    public required int UnfinishedPerContact { get; init; }

    public required int UnfinishedPublicPerSite { get; init; }
}

internal sealed record LiveSettings
{
    /// <summary>Zero to one hour. When set, replaces the default 30-second ceiling and also caps explicit scope ages.</summary>
    public TimeSpan? MaxDecisionAge { get; init; }

    public required TimeSpan RecheckEvery { get; init; }

    /// <summary>A stream ends after this time or with the token.</summary>
    public required TimeSpan StreamDuration { get; init; }

    public required int StreamsPerContact { get; init; }

    public required int StreamsPerInstance { get; init; }

    public required int StreamsPerVisitorAddress { get; init; }

    public required int TopicsPerStream { get; init; }

    public required int TopicsPerContact { get; init; }

    /// <summary>A write that takes longer ends the stream.</summary>
    public required TimeSpan SlowReader { get; init; }
}

internal sealed record FileSettings
{
    /// <summary>Largest temporary file.</summary>
    public required int MaxMb { get; init; }

    public required int PerContactMb { get; init; }

    public required int PerSiteMb { get; init; }

    public required int TotalMb { get; init; }

    /// <summary>Files of one owner on one site at the same time. Otherwise tiny files of one contact could take every place.</summary>
    public required int FilesPerContact { get; init; }

    public required bool RequireScanner { get; init; }

    /// <summary>Time for one scan.</summary>
    public required TimeSpan Scan { get; init; }
}

/// <summary>A PEM file with a certificate and its private key, for client credentials.</summary>
/// <remarks><c>Path</c>: Key path, for messages.</remarks>
internal sealed record CertificateSettings(string Path, string File, string? KeyFile);

/// <summary>An outside service. Which settings are needed follows from its registered sign-in.</summary>
internal sealed record ServiceSettings
{
    public required string Path { get; init; }

    /// <summary>Always ends with a slash.</summary>
    public required Uri Url { get; init; }

    /// <summary>Private or special networks that this service may use.</summary>
    public required IReadOnlyList<IPNetwork> AllowedNetworks { get; init; }

    /// <summary>For one attempt.</summary>
    public required TimeSpan Timeout { get; init; }

    public required int MaxParallel { get; init; }

    public required int MaxResponseMb { get; init; }

    public int MaxRetries { get; init; } = 2;

    public bool RefreshOnUnauthorized { get; init; } = true;

    public bool LogCalls { get; init; } = true;

    public TimeSpan TokenTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan? TokenReuse { get; init; }

    /// <summary>The names of the limits above that are written in the settings. The code of the host cannot change these.</summary>
    public required IReadOnlySet<string> StatedLimits { get; init; }

    /// <summary>For <see cref="ServiceSignIn.FromSettings(string)"/>, and only there. Null when it is not written.</summary>
    public required ConfiguredSignIn? SignIn { get; init; }

    /// <summary>The header for <see cref="Key"/>, when the settings choose the sign-in.</summary>
    public required string? KeyHeader { get; init; }

    /// <summary>For <see cref="ServiceSignIn.ApiKey"/>.</summary>
    public required Secret Key { get; init; }

    /// <summary>For client credentials, and for a user-assigned managed identity.</summary>
    public required string? ClientId { get; init; }

    public required Secret ClientSecret { get; init; }

    public required CertificateSettings? Certificate { get; init; }

    public required Uri? TokenUrl { get; init; }

    public required string? Scope { get; init; }
}

/// <summary>A calling system. Which settings are needed follows from its registered sign-in.</summary>
internal sealed record CallerSettings
{
    public TimeSpan ReceiveTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan SignatureWindow { get; init; } = TimeSpan.FromMinutes(5);

    public bool LogReceipts { get; init; } = true;

    public required string Path { get; init; }

    /// <summary><c>sha256:</c> and 64 hexadecimal digits each. Any number can be active.</summary>
    public required Secret KeyHashes { get; init; }

    /// <summary>For signatures. Any number can be active.</summary>
    public required Secret Secrets { get; init; }

    public required string? Issuer { get; init; }

    public required string? Audience { get; init; }

    public required string? TenantId { get; init; }

    public required IReadOnlyList<string> ClientIds { get; init; }

    /// <summary>Keys of an issuer that publishes none. Empty: they are read from the issuer's OpenID Connect address.</summary>
    public required IReadOnlyList<PublicKeySettings> PublicKeys { get; init; }

    public required int BodyKb { get; init; }

    public required int PerMinute { get; init; }
}

/// <summary>A receiver of outgoing webhooks.</summary>
/// <remarks>
/// <c>Types</c>: Registered webhook types it receives.<br/>
/// <c>Sites</c>: Names of the sites whose webhooks it receives. Empty: every site.<br/>
/// <c>Secrets</c>: <c>whsec_</c> secrets. With two, both sign.
/// </remarks>
internal sealed record WebhookEndpointSettings(
    string Name, string Path, Uri Url, IReadOnlyList<string> Types, IReadOnlyList<string> Sites, Secret Secrets, IReadOnlyList<IPNetwork> AllowedNetworks, TimeSpan Timeout)
{
    public int Attempts { get; init; } = 10;

    public TimeSpan? RetryDelay { get; init; }

    public TimeSpan MaxAge { get; init; } = TimeSpan.FromDays(3);

    public int PauseAfterFailures { get; init; } = 20;

    public TimeSpan PauseAfter { get; init; } = TimeSpan.FromHours(1);

    public bool Accepts(string site, string type) => (Sites.Count == 0 || Sites.Contains(site)) && Types.Contains(type);
}

/// <summary>Sign-in of staff with Entra ID.</summary>
internal sealed record AdminSettings
{
    public required IReadOnlySet<string> DisabledActions { get; init; }
    public required IReadOnlySet<string> ViewerPages { get; init; }
    public required IReadOnlySet<string> DataLists { get; init; }
    public required bool DataAdminsOnly { get; init; }
    public required int ExportRows { get; init; }
    public required int DataPageSize { get; init; }
    public required TimeSpan SessionLifetime { get; init; }
    public required TimeSpan RoleCache { get; init; }
    public required TimeSpan OfflineRoleAge { get; init; }

    public bool IsEnabled(string action) => !DisabledActions.Contains("*") && !DisabledActions.Contains(action);

    /// <summary>The roles "Portaqor Admin" and "Portaqor Viewer" in Portaqor's Dataverse solution. A solution keeps the ID of a role everywhere.</summary>
    public static readonly Guid AdminRole = new("118ea55b-5771-454f-9682-987143a58de5"), ViewerRole = new("7531e048-3f20-4580-be41-81748def28d6");

    /// <summary>Root roles, compared by ID, because anybody who makes roles can choose a name. Default: those of Portaqor's solution.</summary>
    public required Guid AdminRoleId { get; init; }

    /// <inheritdoc cref="AdminRoleId"/>
    public required Guid ViewerRoleId { get; init; }

    public required Uri PublicUrl { get; init; }

    public required string TenantId { get; init; }

    public required string ClientId { get; init; }

    public required Secret ClientSecret { get; init; }

    public required CertificateSettings? Certificate { get; init; }

    /// <summary>Default: the public cloud with <see cref="TenantId"/>.</summary>
    public required Uri Authority { get; init; }

    public required IReadOnlyList<string> Scopes { get; init; }

    /// <summary>Link to the telemetry system. <c>{trace}</c> and <c>{reference}</c> are replaced.</summary>
    public required string? TelemetryUrl { get; init; }

    /// <summary>A session ends so long after the last action of its person. It never lasts longer than eight hours.</summary>
    public required TimeSpan IdleTimeout { get; init; }

    /// <summary>Every change needs a reason, such as a ticket number.</summary>
    public required bool RequireReason { get; init; }

    /// <summary>Address in another system for rows of a table, by logical name. <c>{id}</c> and <c>{environment}</c> are replaced.</summary>
    public required IReadOnlyDictionary<string, string> RecordLinks { get; init; }

    /// <summary>Audience of the tokens that open the read-only data below <c>/admin/data</c>. Null: there is no such address.</summary>
    public required string? DataAudience { get; init; }
}
