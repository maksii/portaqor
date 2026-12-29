using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Portaqor.Configuration;

/// <summary>Reads the <c>Portaqor</c> section. Defaults are in this file and nowhere else.</summary>
internal static partial class SettingsLoader
{
    private const string ConnectionPath = "ConnectionStrings:Portaqor";

    /// <summary>A mistake that is reported already. Without a name of its own, because the message lists the names.</summary>
    private const ConfiguredSignIn UnknownSignIn = (ConfiguredSignIn)(-1);

    private const int MostParallel = 1000;
    private const int LargestResponseMb = 1024;

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestService = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    /// <summary>
    /// Returns the settings, and adds one problem for each mistake. With problems the result is incomplete and must not be used to
    /// serve.
    /// </summary>
    public static PortaqorSettings Load(IConfiguration configuration, List<string> problems, IReadOnlyList<RenamedSetting>? renamed = null)
    {
        var findings = new SettingsFindings(problems, renamed ?? RenamedSetting.All);
        var secrets = findings.Secrets;
        var reader = new SettingsReader(configuration, "Portaqor", findings);
        var environments = Environments(reader);
        var disabled = Disabled(reader, problems);
        var decisions = reader.Section("Decisions");
        var settings = new PortaqorSettings
        {
            Environments = environments,
            Sites = Sites(reader, environments),
            Database = Database(configuration, reader.Section("Database"), problems, secrets),
            Limits = Limits(reader.Section("Limits")),
            Startup = Startup(reader.Section("Startup")),
            Diagnostics = Diagnostics(reader.Section("Diagnostics")),
            Retention = Retention(reader.Section("Retention")),
            Proxy = Proxy(reader.Section("Proxy")),
            Workers = Workers(reader.Section("Workers")),
            Live = Live(reader.Section("Live")),
            Files = Files(reader.Section("Files")),
            Services = reader.Named("Services").ToDictionary(entry => entry.Name, entry => Service(entry.Reader), StringComparer.Ordinal),
            Callers = reader.Named("Callers").ToDictionary(entry => entry.Name, entry => Caller(entry.Reader), StringComparer.Ordinal),
            WebhookEndpoints = reader.Named("WebhookEndpoints").ToDictionary(entry => entry.Name, entry => Endpoint(entry.Name, entry.Reader), StringComparer.Ordinal),
            AccessPaths = reader.Named("AccessPaths").ToDictionary(entry => entry.Name, entry => AccessPath(entry.Name, entry.Reader), StringComparer.Ordinal),
            Admin = reader.Has("Admin") ? Admin(reader.Section("Admin")) : null,
            MaxDecisionAge = decisions.Duration("MaxAge", TimeSpan.FromSeconds(60), TimeSpan.Zero, TimeSpan.FromHours(1)),
            MaxRecordAge = decisions.Duration("MaxRecordAge", TimeSpan.FromHours(1), TimeSpan.Zero, TimeSpan.FromHours(1)),
            Paused = reader.Flag("Paused"),
            Disabled = disabled,
            HideDevelopmentHints = reader.Flag("HideDevelopmentHints"),
            Secrets = secrets,
        };
        decisions.Finish();
        reader.Finish();
        return settings with { Warnings = [.. findings.Warnings.Order(StringComparer.Ordinal)] };
    }

    internal static IReadOnlyList<string> Disabled(SettingsReader reader, List<string> problems)
    {
        foreach (var entry in reader.Items("Disabled"))
        {
            if (entry.Value is null) problems.Add($"{entry.Path} must be a nonempty registration name.");
            else entry.Finish();
        }

        return reader.Texts("Disabled");
    }

    private static List<EnvironmentSettings> Environments(SettingsReader reader)
    {
        var single = reader.Has("Dataverse");
        var named = reader.Named("Environments");
        if (single && named.Count > 0) reader.Problem("Dataverse", "and Portaqor:Environments cannot be used together. Use Dataverse for one environment.");
        if (!single && named.Count == 0) reader.Problem("Dataverse", "is required: it holds the Url of the Dataverse environment.");
        var entries = named.Select(entry => (Name: (string?)entry.Name, entry.Reader)).ToList();
        if (single) entries.Insert(0, (null, reader.Section("Dataverse")));

        var environments = new List<EnvironmentSettings>();
        foreach (var (name, section) in entries)
        {
            var url = section.Address("Url", required: true);
            if (url is not null && url.AbsolutePath != "/") section.Problem("Url", "must not have a path.");
            var own = name ?? section.Text("Name") ?? "main";
            if (name is null && !Names.IsRegistration(own)) section.Problem("Name", $"must have {Names.RegistrationForm}.");
            environments.Add(new EnvironmentSettings(own, url ?? new Uri("https://missing.invalid"), name is null || entries.Count == 1 || section.Flag("Primary")));
            if (name is not null && entries.Count == 1) section.Flag("Primary");
            section.Finish();
        }

        if (named.Count > 1 && environments.Count(environment => environment.Primary) != 1)
            reader.Problem("Environments", "needs Primary: true on exactly one environment. Staff roles are read there.");
        return environments;
    }

    private static List<SiteSettings> Sites(SettingsReader reader, List<EnvironmentSettings> environments)
    {
        var single = reader.Has("Site");
        var named = reader.Named("Sites");
        if (single && named.Count > 0) reader.Problem("Site", "and Portaqor:Sites cannot be used together. Use Site for one portal.");
        if (!single && named.Count == 0) reader.Problem("Site", "is required: it describes the portal.");
        var entries = named.Select(entry => (Name: (string?)entry.Name, entry.Reader)).ToList();
        if (single) entries.Insert(0, (null, reader.Section("Site")));

        var sites = entries.Select(entry => Site(entry.Name, entry.Reader, environments)).ToList();
        Unique("Issuer", site => site.Issuers);
        Unique("Origin", site => site.Origins);
        Unique("WebsiteId", site => site.WebsiteId == Guid.Empty ? [] : [$"{site.Environment}/{site.WebsiteId}"]);
        return sites;

        // A token names only its issuer, so two sites with one issuer could not be told apart.
        void Unique(string key, Func<SiteSettings, IReadOnlyList<string>> values)
        {
            var twice = sites.SelectMany(site => values(site).Distinct(StringComparer.OrdinalIgnoreCase).Select(value => (value, site)))
                .GroupBy(entry => entry.value, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1);
            foreach (var group in twice)
                reader.Problem("Sites", $"use the same {key} twice: {string.Join(" and ", group.Select(entry => $"{entry.site.Path}:{key}"))}.");
        }
    }

    private static SiteSettings Site(string? name, SettingsReader section, List<EnvironmentSettings> environments)
    {
        var own = name ?? section.Text("Name", required: true) ?? "";
        if (name is null && own.Length > 0 && !Names.IsRegistration(own)) section.Problem("Name", $"must have {Names.RegistrationForm}.");
        if (own == "hooks") section.Problem("Name", "cannot be 'hooks', because /v1/hooks is the address of incoming events.");
        var environment = section.Text("Environment", required: environments.Count > 1) ?? environments.FirstOrDefault()?.Name ?? "";
        if (environments.Count > 0 && environments.All(known => known.Name != environment)) section.Problem("Environment", $"names '{environment}', which is not configured.");

        var issuers = section.Texts("Issuer", required: true);
        foreach (var issuer in issuers.Where(issuer => !Issuer().IsMatch(issuer)))
            section.Problem("Issuer", $"must be the bare host name that the portal writes into its tokens, without https:// and without a slash, not '{issuer}'.");
        var origins = section.Texts("Origin", required: true).Select(origin => Origin(section, origin)).OfType<string>().ToList();
        var clientId = section.Text("ClientId", required: true) ?? "";
        if (clientId.Length > 0 && !ClientId().IsMatch(clientId)) section.Problem("ClientId", "must have 1 to 36 letters, digits or hyphens.");

        var keys = PublicKeys(section);
        if (keys.Count == 0) section.Problem("PublicKeys", "is required: name at least one PEM file with the portal's public key or certificate.");
        var model = section.Choice<PermissionModel>("PermissionModel");
        var actAs = section.Choice("ActAs", ActAs.Application);
        if (actAs is ActAs.PortalUser && model is PermissionModel.Standard && section.Has("PermissionModel"))
            section.Problem("ActAs", "can be PortalUser only with PermissionModel Enhanced: with Standard a contact has no user in Dataverse.");
        var settings = new SiteSettings(own, section.Path, environment, section.Id("WebsiteId"), model, actAs, issuers, origins, clientId, keys)
        {
            RequireChildPermissionRoles = section.Flag("RequireChildPermissionRoles"),
        };
        section.Finish();
        return settings;
    }

    private static List<PublicKeySettings> PublicKeys(SettingsReader section)
    {
        var keys = new List<PublicKeySettings>();
        foreach (var entry in section.Items("PublicKeys"))
        {
            if (entry.Value is { } plain)
            {
                keys.Add(new PublicKeySettings(entry.Path, plain, null));
                continue;
            }

            if (entry.Text("File", required: true) is { } file) keys.Add(new PublicKeySettings(entry.Path, file, entry.Date("ExpiresOn")));
            entry.Finish();
        }

        if (section.Text("PublicKeys") is { } single) keys.Add(new PublicKeySettings($"{section.Path}:PublicKeys", single, null));
        return keys;
    }

    private static string? Origin(SettingsReader section, string text)
    {
        if (SiteRuntime.NormalizeOrigin(text) is { } origin) return origin;
        section.Problem("Origin", "must be scheme and host, such as https://portal.example.com, without a path or slash at the end.");
        return null;
    }

    private static DatabaseSettings Database(IConfiguration configuration, SettingsReader section, List<string> problems, List<Secret> secrets)
    {
        var connection = new Secret(configuration, ConnectionPath);
        secrets.Add(connection);
        if (!connection.IsSet) problems.Add($"{ConnectionPath} is required: the connection string of the PostgreSQL database.");
        var settings = new DatabaseSettings(connection, section.Secret("DirectConnectionString"), section.Flag("AutoUpgrade"), section.Flag("RequirePrivateLogs"));
        section.Finish();
        return settings;
    }

    private static LimitSettings Limits(SettingsReader section)
    {
        var settings = new LimitSettings
        {
            BodyKb = section.Number("BodyKb", 1024, most: 102_400),
            Duration = section.Duration("Duration", TimeSpan.FromSeconds(30), Second, TimeSpan.FromMinutes(10)),
            PerMinute = section.Number("PerMinute", 60),
            PublicPerAddressPerMinute = section.Number("PublicPerAddressPerMinute", 300),
            FailedPublicCall = section.Duration("FailedPublicCall", TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(10)),
            Evaluator = section.Duration("Evaluator", TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1), TimeSpan.FromMinutes(1)),
            PublicDataversePercent = section.Number("PublicDataversePercent", 10, most: 100),
            PublicCapacityPercent = section.Number("PublicCapacityPercent", 20, most: 100),
        };
        section.Finish();
        return settings;
    }

    private static StartupSettings Startup(SettingsReader section)
    {
        var longest = TimeSpan.FromSeconds(90);
        var settings = new StartupSettings(section.Flag("RequireAllEnvironments"), section.Duration("GracePeriod", longest, Second, longest));
        section.Finish();
        return settings;
    }

    private static DiagnosticSettings Diagnostics(SettingsReader section)
    {
        var settings = new DiagnosticSettings(section.Flag("OmitNetwork"), section.Flag("OmitReasons"), section.Number("MaxDetailHours", 24, 0, 24));
        section.Finish();
        return settings;
    }

    private static RetentionSettings Retention(SettingsReader section)
    {
        var jobs = Age("Jobs", TimeSpan.FromDays(30));
        var problems = Age("Problems", TimeSpan.FromDays(30));
        var settings = new RetentionSettings
        {
            Audit = Age("Audit", TimeSpan.FromDays(180)),
            Jobs = jobs,
            Problems = problems,
            Logs = Age("Logs", problems),
            RefusalCounts = Age("RefusalCounts", problems),
            ScheduleRuns = Age("ScheduleRuns", jobs),
            Deliveries = Age("Deliveries", TimeSpan.FromDays(30)),
            EventKeys = Age("EventKeys", TimeSpan.FromDays(30)),
            RequestKeys = Age("RequestKeys", Day),
            StreamEvents = Age("StreamEvents", TimeSpan.FromMinutes(10)),
            Notifications = Age("Notifications", Day),
            TemporaryFiles = section.Duration("TemporaryFiles", Day, Second, Day),
            VisitorJobKeys = Age("VisitorJobKeys", Day),
        };
        section.Finish();
        return settings;

        TimeSpan Age(string key, TimeSpan otherwise) => section.Duration(key, otherwise, Second, TimeSpan.FromDays(3650));
    }

    private static ProxySettings Proxy(SettingsReader section)
    {
        var settings = new ProxySettings(
            section.Flag("None"),
            Networks(section, "KnownNetworks"),
            [.. section.Texts("KnownProxies").Select(text => IPAddress.TryParse(text, out var address) ? address : Refused(text)).OfType<IPAddress>()],
            section.Number("ForwardLimit", 1, most: 10));
        if (settings.None && settings.HasProxy) section.Problem("None", "is true, but proxies are listed.");
        section.Finish();
        return settings;

        IPAddress? Refused(string text)
        {
            section.Problem("KnownProxies", $"has '{text}', which is not an IP address.");
            return null;
        }
    }

    private static List<IPNetwork> Networks(SettingsReader section, string key)
    {
        var networks = new List<IPNetwork>();
        foreach (var text in section.Texts(key))
        {
            // .NET reads 10.0.0.5/8 as the whole network 10.0.0.0/8. Whoever wrote that probably meant one address.
            if (IPNetwork.TryParse(text, out var network) && IPAddress.TryParse(text.Split('/')[0], out var address) && address.Equals(network.BaseAddress)) networks.Add(network);
            else section.Problem(key, $"has '{text}', which is not a network such as 10.20.0.0/16. The part after the mask must be zero.");
        }

        return networks;
    }

    private static WorkerSettings Workers(SettingsReader section)
    {
        var roles = section.Texts("Roles");
        foreach (var role in roles.Where(role => role is not ("Api" or "Worker"))) section.Problem("Roles", $"has '{role}'. Use Api, Worker or both.");
        var worker = roles.Count == 0 || roles.Contains("Worker");
        var settings = new WorkerSettings
        {
            Count = section.Number("Count", 8, most: 1000),
            Api = roles.Count == 0 || roles.Contains("Api"),
            Worker = worker,
            RunningPerContact = section.Number("RunningPerContact", 2),
            RunningPerSite = section.Has("RunningPerSite") ? section.Number("RunningPerSite", 1) : null,
            RunningPublicPerSite = section.Number("RunningPublicPerSite", 1),
            UnfinishedPerContact = section.Number("UnfinishedPerContact", 20),
            UnfinishedPublicPerSite = section.Number("UnfinishedPublicPerSite", 100),
        };
        section.Finish();
        return worker ? settings : settings with { Count = 0 };
    }

    private static LiveSettings Live(SettingsReader section)
    {
        var settings = new LiveSettings
        {
            MaxDecisionAge = section.Has("MaxDecisionAge") ? section.Duration("MaxDecisionAge", TimeSpan.FromSeconds(30), TimeSpan.Zero, TimeSpan.FromHours(1)) : null,
            RecheckEvery = section.Duration("RecheckEvery", TimeSpan.FromSeconds(28), Second, TimeSpan.FromSeconds(28)),
            StreamDuration = section.Duration("StreamDuration", TimeSpan.FromSeconds(200), Second, TimeSpan.FromHours(1)),
            StreamsPerContact = section.Number("StreamsPerContact", 10),
            StreamsPerInstance = section.Number("StreamsPerInstance", 5000),
            StreamsPerVisitorAddress = section.Number("StreamsPerVisitorAddress", 3),
            TopicsPerStream = section.Number("TopicsPerStream", 50, most: 500),
            TopicsPerContact = section.Number("TopicsPerContact", 200),
            SlowReader = section.Duration("SlowReader", TimeSpan.FromSeconds(10), Second, TimeSpan.FromMinutes(1)),
        };
        section.Finish();
        return settings;
    }

    private static FileSettings Files(SettingsReader section)
    {
        var settings = new FileSettings
        {
            MaxMb = section.Number("MaxMb", 25, most: 10_240),
            PerContactMb = section.Number("PerContactMb", 100),
            PerSiteMb = section.Number("PerSiteMb", 2048),
            TotalMb = section.Number("TotalMb", 5120),
            FilesPerContact = section.Number("FilesPerContact", 20),
            RequireScanner = section.Flag("RequireScanner"),
            Scan = section.Duration("Scan", TimeSpan.FromSeconds(60), Second, TimeSpan.FromHours(1)),
        };
        section.Finish();
        return settings;
    }

    private static ServiceSettings Service(SettingsReader section)
    {
        var networks = Networks(section, "AllowedNetworks");
        // Plain HTTP only into a network that the operator named.
        var url = section.Address("Url", required: true, allowHttp: networks.Count > 0);
        var settings = new ServiceSettings
        {
            Path = section.Path,
            Url = WithSlash(url ?? new Uri("https://missing.invalid/")),
            AllowedNetworks = networks,
            Timeout = section.Duration(nameof(ServiceLimits.Timeout), TimeSpan.FromSeconds(30), Second, LongestService),
            MaxParallel = section.Number(nameof(ServiceLimits.MaxParallel), 16, most: MostParallel),
            MaxResponseMb = section.Number(nameof(ServiceLimits.MaxResponseMb), 10, most: LargestResponseMb),
            MaxRetries = section.Number(nameof(ServiceLimits.MaxRetries), 2, least: 0, most: 5),
            TokenTimeout = section.Duration(nameof(ServiceLimits.TokenTimeout), TimeSpan.FromSeconds(10), Second, LongestService),
            TokenReuse = section.Has(nameof(ServiceLimits.TokenReuse))
                ? section.Duration(nameof(ServiceLimits.TokenReuse), TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromDays(1))
                : null,
            LogCalls = !section.Has(nameof(ServiceLimits.LogCalls)) || section.Flag(nameof(ServiceLimits.LogCalls)),
            RefreshOnUnauthorized = !section.Has(nameof(ServiceLimits.RefreshOnUnauthorized)) || section.Flag(nameof(ServiceLimits.RefreshOnUnauthorized)),
            StatedLimits = new[] { nameof(ServiceLimits.Timeout), nameof(ServiceLimits.MaxParallel), nameof(ServiceLimits.MaxResponseMb),
                nameof(ServiceLimits.MaxRetries), nameof(ServiceLimits.RefreshOnUnauthorized), nameof(ServiceLimits.LogCalls),
                nameof(ServiceLimits.TokenTimeout), nameof(ServiceLimits.TokenReuse) }.Where(section.Has).ToHashSet(StringComparer.Ordinal),
            SignIn = section.Text("SignIn") is null ? null : section.Choice("SignIn", UnknownSignIn),
            KeyHeader = section.Text("KeyHeader"),
            Key = section.Secret("Key"),
            ClientId = section.Text("ClientId"),
            ClientSecret = section.Secret("ClientSecret"),
            Certificate = Certificate(section),
            TokenUrl = section.Address("TokenUrl", allowHttp: networks.Count > 0),
            Scope = section.Text("Scope"),
        };
        section.Finish();
        return settings;
    }

    /// <summary>What the host registers for a service, as far as the settings do not say it. Wrong values are problems, also when a setting wins.</summary>
    public static ServiceSettings WithLimits(ServiceSettings settings, ServiceLimits limits, string label, List<string> problems)
    {
        if (limits.Timeout < Second || limits.Timeout > LongestService) problems.Add($"{label}: the limit Timeout must be from {Second:c} to {LongestService:c}.");
        if (limits.TokenTimeout < Second || limits.TokenTimeout > LongestService) problems.Add($"{label}: the limit TokenTimeout must be from {Second:c} to {LongestService:c}.");
        if (limits.TokenReuse < TimeSpan.Zero || limits.TokenReuse > TimeSpan.FromDays(1)) problems.Add($"{label}: the limit TokenReuse must be from zero to one day.");
        if (limits.MaxRetries is < 0 or > 5) problems.Add($"{label}: the limit MaxRetries must be from 0 to 5.");
        if (limits.MaxParallel is < 1 or > MostParallel) problems.Add($"{label}: the limit MaxParallel must be from 1 to {MostParallel}.");
        if (limits.MaxResponseMb is < 1 or > LargestResponseMb) problems.Add($"{label}: the limit MaxResponseMb must be from 1 to {LargestResponseMb}.");
        return settings with
        {
            Timeout = Pick(nameof(limits.Timeout), limits.Timeout, settings.Timeout),
            MaxRetries = Pick(nameof(limits.MaxRetries), limits.MaxRetries, settings.MaxRetries),
            TokenTimeout = Pick(nameof(limits.TokenTimeout), limits.TokenTimeout, settings.TokenTimeout),
            TokenReuse = settings.TokenReuse ?? limits.TokenReuse,
            LogCalls = Pick(nameof(limits.LogCalls), limits.LogCalls, settings.LogCalls),
            RefreshOnUnauthorized = Pick(nameof(limits.RefreshOnUnauthorized), limits.RefreshOnUnauthorized, settings.RefreshOnUnauthorized),
            MaxParallel = Pick(nameof(limits.MaxParallel), limits.MaxParallel, settings.MaxParallel),
            MaxResponseMb = Pick(nameof(limits.MaxResponseMb), limits.MaxResponseMb, settings.MaxResponseMb),
        };

        T Pick<T>(string name, T? registered, T configured) where T : struct => settings.StatedLimits.Contains(name) ? configured : registered ?? configured;
    }

    private static CertificateSettings? Certificate(SettingsReader parent)
    {
        if (!parent.Has("Certificate")) return null;
        var section = parent.Section("Certificate");
        var settings = new CertificateSettings(section.Path, section.Text("File", required: true) ?? "", section.Text("KeyFile"));
        section.Finish();
        return settings;
    }

    private static CallerSettings Caller(SettingsReader section)
    {
        var settings = new CallerSettings
        {
            ReceiveTimeout = section.Duration("ReceiveTimeout", TimeSpan.FromSeconds(30), Second, TimeSpan.FromMinutes(5)),
            SignatureWindow = section.Duration("SignatureWindow", TimeSpan.FromMinutes(5), Second, TimeSpan.FromMinutes(5)),
            LogReceipts = !section.Has("LogReceipts") || section.Flag("LogReceipts"),
            Path = section.Path,
            KeyHashes = section.Secret("KeyHashes"),
            Secrets = section.Secret("Secrets"),
            Issuer = section.Text("Issuer"),
            Audience = section.Text("Audience"),
            TenantId = section.Text("TenantId"),
            ClientIds = section.Texts("ClientIds"),
            PublicKeys = PublicKeys(section),
            BodyKb = section.Number("BodyKb", 1024, most: 102_400),
            PerMinute = section.Number("PerMinute", 6000),
        };
        if (settings.KeyHashes.Values.Any(hash => !KeyHash().IsMatch(hash)))
            section.Problem("KeyHashes", "takes only hashes: 'sha256:' and the 64 hexadecimal digits of the SHA-256 of the key. Never write the key itself here.");
        section.Finish();
        return settings;
    }

    private static WebhookEndpointSettings Endpoint(string name, SettingsReader section)
    {
        var networks = Networks(section, "AllowedNetworks");
        var settings = new WebhookEndpointSettings(
            name,
            section.Path,
            section.Address("Url", required: true, allowHttp: networks.Count > 0) ?? new Uri("https://missing.invalid/"),
            section.Texts("Types", required: true),
            section.Texts("Sites"),
            section.Secret("Secrets", required: true),
            networks,
            section.Duration("Timeout", TimeSpan.FromSeconds(30), Second, TimeSpan.FromMinutes(5)))
        {
            Attempts = section.Number("Attempts", 10, most: 10),
            RetryDelay = section.Has("RetryDelay") ? section.Duration("RetryDelay", Second, Second, TimeSpan.FromDays(1)) : null,
            MaxAge = section.Duration("MaxAge", TimeSpan.FromDays(3), Second, TimeSpan.FromDays(3)),
            PauseAfterFailures = section.Number("PauseAfterFailures", 20, least: 2, most: 1000),
            PauseAfter = section.Duration("PauseAfter", TimeSpan.FromHours(1), TimeSpan.Zero, TimeSpan.FromDays(3)),
        };
        if (settings.Secrets.Values.Any(secret => !IsWebhookSecret(secret))) section.Problem("Secrets", "must be 'whsec_' followed by Base64 of 24 to 64 bytes.");
        section.Finish();
        return settings;
    }

    /// <summary>The form that Standard Webhooks prescribes.</summary>
    internal static bool IsWebhookSecret(string secret)
    {
        Span<byte> bytes = stackalloc byte[96];
        return secret.StartsWith("whsec_", StringComparison.Ordinal) && secret.Length <= 134
            && Convert.TryFromBase64String(secret["whsec_".Length..], bytes, out var count) && count is >= 24 and <= 64;
    }

    private static AccessPathSettings AccessPath(string name, SettingsReader section)
    {
        var target = Table(section, "Target");
        var steps = new List<PathStep>();
        foreach (var step in section.Items("Steps"))
        {
            var where = PathConditions(step);
            var via = step.Text("Via", required: true) ?? "";
            if (via.Length > 0 && !Names.IsRelationship(via)) step.Problem("Via", "must be a lookup column or the name of a many-to-many relationship.");
            // Not needed, but it makes a path easier to read. It must then be true.
            var before = steps.Count == 0 ? "contact" : steps[^1].To;
            if (step.Text("From") is { } from && from != before) step.Problem("From", $"must be '{before}', the table that the path has reached.");
            steps.Add(new PathStep(Table(step, "To"), via, where, step.Flag("IncludeDescendants")));
            step.Finish();
        }

        if (steps.Count == 0) section.Problem("Steps", "is required: the joins from the contact to the target.");
        else if (steps[^1].To != target) section.Problem("Steps", $"must end at the target '{target}', not at '{steps[^1].To}'.");
        var allows = Privileges(section);

        section.Finish();
        return new AccessPathSettings(name, section.Path, target, steps, allows);
    }

    private static Privilege Privileges(SettingsReader section)
    {
        var allows = Privilege.None;
        foreach (var text in section.Texts("Allows", required: true))
        {
            var privilege = text switch
            {
                "read" => Privilege.Read,
                "create" => Privilege.Create,
                "write" => Privilege.Write,
                "delete" => Privilege.Delete,
                "append" => Privilege.Append,
                "appendTo" => Privilege.AppendTo,
                _ => Privilege.None,
            };
            if (privilege is Privilege.None) section.Problem("Allows", $"has '{text}'. Use read, create, write, delete, append or appendTo.");
            allows |= privilege;
        }

        return allows;
    }

    private static List<PathCondition> PathConditions(SettingsReader step)
    {
        var where = new List<PathCondition>();
        foreach (var text in step.Texts("Where"))
        {
            try
            {
                where.Add(PathConditionParser.Parse(text));
            }
            catch (FormatException exception)
            {
                step.Problem("Where", $"'{text}' {exception.Message}");
            }
        }

        return where;
    }

    private static string Table(SettingsReader section, string key)
    {
        var table = section.Text(key, required: true) ?? "";
        if (table.Length > 0 && !Names.IsColumn(table)) section.Problem(key, $"must be the logical name of a table: {Names.ColumnForm}.");
        return table;
    }

    private static AdminSettings Admin(SettingsReader section)
    {
        var tenant = section.Text("TenantId", required: true) ?? "";
        var clientId = section.Text("ClientId", required: true) ?? "";
        var publicUrl = section.Address("PublicUrl", required: true);
        if (publicUrl is not null && publicUrl.AbsolutePath != "/") section.Problem("PublicUrl", "must not have a path. The page is always at /admin.");
        var scopes = section.Texts("Scopes");
        var settings = new AdminSettings
        {
            PublicUrl = publicUrl ?? new Uri("https://missing.invalid/"),
            TenantId = tenant,
            ClientId = clientId,
            ClientSecret = section.Secret("ClientSecret"),
            Certificate = Certificate(section),
            Authority = section.Address("Authority") ?? new Uri($"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/v2.0"),
            Scopes = scopes.Count > 0 ? scopes : ["openid", "profile"],
            TelemetryUrl = section.Text("TelemetryUrl"),
            AdminRoleId = section.Id("AdminRoleId", AdminSettings.AdminRole),
            ViewerRoleId = section.Id("ViewerRoleId", AdminSettings.ViewerRole),
            IdleTimeout = section.Duration("IdleTimeout", TimeSpan.FromHours(8), TimeSpan.FromMinutes(5), TimeSpan.FromHours(8)),
            SessionLifetime = section.Duration("SessionLifetime", TimeSpan.FromHours(8), TimeSpan.FromMinutes(5), TimeSpan.FromHours(8)),
            RoleCache = section.Duration("RoleCache", TimeSpan.FromMinutes(5), TimeSpan.Zero, TimeSpan.FromMinutes(5)),
            OfflineRoleAge = section.Duration("OfflineRoleAge", TimeSpan.FromHours(1), TimeSpan.Zero, TimeSpan.FromHours(1)),
            ExportRows = section.Number("ExportRows", 10_000, 1, 10_000),
            DataPageSize = section.Number("DataPageSize", 500, 1, 500),
            DataAdminsOnly = section.Flag("DataAdminsOnly"),
            ViewerPages = section.Choices("ViewerPages", [
                "overview", "jobs", "job", "schedules", "incoming", "webhooks", "reference", "problems", "audit", "logging", "temporary", "sessions",
            ], defaultAll: true),
            DataLists = section.Choices("DataLists", ["jobs", "job", "audit", "problems", "overview", "incoming", "webhooks"], defaultAll: true),
            DisabledActions = section.Choices("DisabledActions", [
                "*", "job.cancel", "job.retry", "job.resubmit", "job.release", "schedule.run", "webhook.send_again",
                "webhook.resume", "webhook.pause", "log.detail", "session.end", "audit.export", "problem.export", "log.end",
            ]),
            RequireReason = section.Flag("RequireReason"),
            RecordLinks = RecordLinks(section),
            DataAudience = section.Text("DataAudience"),
        };
        if (settings.AdminRoleId == settings.ViewerRoleId) section.Problem("AdminRoleId", "must not be the same role as ViewerRoleId.");
        if (tenant.Length > 0 && (!Guid.TryParseExact(tenant, "D", out var id) || id == Guid.Empty)) section.Problem("TenantId", "must be the GUID of one tenant.");
        if (!settings.Scopes.Any(value => value.Split(' ').Contains("openid", StringComparer.Ordinal)))
            section.Problem("Scopes", "must include openid to obtain an ID token.");
        if (settings.ClientSecret.IsSet == settings.Certificate is not null) section.Problem("ClientSecret", "or Certificate is required, and not both.");
        if (settings.TelemetryUrl is { } link && (!Uri.TryCreate(link, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("https" or "http") || parsed.UserInfo.Length > 0))
            section.Problem("TelemetryUrl", "must be an http or https address without user information.");
        section.Finish();
        return settings;
    }

    private static Dictionary<string, string> RecordLinks(SettingsReader admin)
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!admin.Has("RecordLinks")) return links;
        var section = admin.Section("RecordLinks");
        foreach (var (table, address) in section.Values())
        {
            if (!Names.IsColumn(table)) section.Problem(table, $"must be the logical name of a table: {Names.ColumnForm}.");
            // The ID may stand in the path or in the query, and never decide which host opens.
            else if (!address.Contains("{id}", StringComparison.Ordinal) || !Uri.TryCreate(address.Replace("{id}", Guid.Empty.ToString("D"), StringComparison.Ordinal).Replace("{environment}", "name", StringComparison.Ordinal), UriKind.Absolute, out var link)
                || link.Scheme is not ("https" or "http") || link.UserInfo.Length > 0 || link.Authority.Contains(Guid.Empty.ToString("D"), StringComparison.Ordinal))
                section.Problem(table, "must be an http or https address with {id} after the host and without user information.");
            else links[table] = address;
        }

        section.Finish();
        return links;
    }

    private static Uri WithSlash(Uri address) => address.AbsolutePath.EndsWith('/') ? address : new Uri(address.AbsoluteUri + "/");

    [GeneratedRegex(@"\A[A-Za-z0-9.-]+(:[0-9]{1,5})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Issuer();

    [GeneratedRegex(@"\A[A-Za-z0-9-]{1,36}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ClientId();

    [GeneratedRegex(@"\Asha256:[0-9A-Fa-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyHash();
}
