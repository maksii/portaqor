using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Portaqor.Testing;

/// <summary>What a <see cref="PortaqorTestHost"/> gets beside the registrations.</summary>
public sealed record PortaqorTestOptions
{
    /// <summary>
    /// Adds the tables, permissions and people before the start. The host checks then that the tables and columns of the registrations exist, so
    /// tables cannot be added later. Rows, roles and people can.
    /// </summary>
    public Action<FakeDataverse, PowerPagesSite> Prepare { get; init; } = (_, _) => { };

    /// <summary>Added last to the settings, so they win. Null removes a value.</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Runs after all registrations of the product, so a service that is added here replaces another one.</summary>
    public Action<IServiceCollection> Services { get; init; } = _ => { };

    /// <summary>What the application maps beside Portaqor.</summary>
    public Action<WebApplication> Map { get; init; } = _ => { };

    /// <summary>
    /// Where PostgreSQL is. A connection string names a server on which the user may create databases. The path of a folder with the programs of
    /// PostgreSQL, or the name of an image for Docker, starts a temporary server. Default: the environment variable
    /// <c>PORTAQOR_TESTING_POSTGRES</c> with one of these, then installed programs, then Docker.
    /// </summary>
    public string? Postgres { get; init; }

    /// <summary>Copy a migrated database. False runs every migration on a fresh database. Either way each test gets a private database.</summary>
    public bool UseDatabaseTemplate { get; init; } = true;

    /// <summary>Forget cached permissions whenever fake data changes. False lets the host expire them as in production.</summary>
    public bool ClearAccessOnChange { get; init; } = true;

    /// <summary>Dataverse requests to retain from startup on. May also be changed on <see cref="RequestLog.Capture"/>.</summary>
    public RequestCapture<DataverseRequest> DataverseRequests { get; init; } = new();

    /// <summary>Portal requests to retain from startup on. May also be changed on <see cref="FakePortal.Capture"/>.</summary>
    public RequestCapture<ReceivedRequest> PortalRequests { get; init; } = new();

    /// <summary>Lowest level to keep. Use <see cref="LogLevel.None"/> to disable host logs.</summary>
    public LogLevel MinimumLogLevel { get; init; } = LogLevel.Information;

    /// <summary>Maximum recent log entries per host instance. Default: keep all.</summary>
    public int LogLimit { get; init; } = int.MaxValue;

    /// <summary>How long to wait for each application instance to start and become ready. Default: 30 seconds.</summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long to wait for a live event, including the first ready event. Default: 30 seconds.</summary>
    public TimeSpan EventTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        if (!Enum.IsDefined(DataModel)) throw new ArgumentOutOfRangeException(nameof(DataModel));
        if (EnhancedAuthorization && DataModel != DataModel.Enhanced)
            throw new ArgumentException("Enhanced authorization requires DataModel.Enhanced.", nameof(DataModel));
        ArgumentNullException.ThrowIfNull(DataverseRequests);
        ArgumentNullException.ThrowIfNull(PortalRequests);
        ArgumentOutOfRangeException.ThrowIfNegative(LogLimit);
        if (!Enum.IsDefined(MinimumLogLevel)) throw new ArgumentOutOfRangeException(nameof(MinimumLogLevel));
        CheckTimeout(StartupTimeout, nameof(StartupTimeout));
        CheckTimeout(EventTimeout, nameof(EventTimeout));

        static void CheckTimeout(TimeSpan timeout, string name)
        {
            if (timeout.TotalMilliseconds is < 1 or >= uint.MaxValue) throw new ArgumentOutOfRangeException(name);
        }
    }

    private readonly DataModel? _dataModel;

    /// <summary>How the site stores its roles and permissions. Defaults to Standard unless enhanced authorization is enabled.</summary>
    public DataModel DataModel
    {
        get => _dataModel ?? (EnhancedAuthorization ? DataModel.Enhanced : DataModel.Standard);
        init => _dataModel = value;
    }

    /// <summary>Enable enhanced authorization with mapped users and generated privileges. Requires enhanced storage. Off by default.</summary>
    public bool EnhancedAuthorization { get; init; }
}
