using Portaqor.Configuration;

namespace Portaqor.Hosting;

/// <summary>
/// A check before the service accepts calls, and in the command <c>check</c>. Each module registers its own in DI. It changes
/// nothing outside the process. While it waits for something, the whole service is not ready. What concerns Dataverse is an
/// <see cref="IEnvironmentCheck"/> instead.
/// </summary>
internal interface IStartupCheck
{
    /// <summary>
    /// Lower runs first, equal ones run together: 10 database, 20 keys of portals, 30 sign-in to Dataverse, 40 tables and columns,
    /// 50 permissions and access paths, 60 everything else.
    /// </summary>
    int Order { get; }

    /// <summary>Null uses the common 30 seconds.</summary>
    TimeSpan? TimeLimit => null;

    /// <summary>For messages and notices.</summary>
    string Name => GetType().Name;

    /// <summary>
    /// Reports what it finds. After <see cref="StartupReport.Waiting"/> it is called again every few seconds until it no longer reports it.
    /// <see cref="ErrorCode.Unavailable"/> and no answer within the time limit count as waiting, every other exception as an error.
    /// </summary>
    Task CheckAsync(StartupReport report, CancellationToken cancellationToken);
}

/// <summary>
/// A startup check that runs once for each environment, all of them side by side and each with its own 30 seconds. While it waits, only calls to
/// that environment answer 503. The checks after it then wait as well, so each can rely on the ones before.
/// </summary>
internal interface IEnvironmentCheck
{
    /// <inheritdoc cref="IStartupCheck.Order"/>
    int Order { get; }

    /// <inheritdoc cref="IStartupCheck.CheckAsync"/>
    Task CheckAsync(StartupReport report, EnvironmentRuntime environment, CancellationToken cancellationToken);
}

/// <summary>What one check found. Safe for concurrent use.</summary>
internal sealed class StartupReport
{
    private readonly Lock _lock = new();
    private readonly List<string> _errors = [];
    private readonly List<string> _warnings = [];
    private readonly List<string> _known = [];
    private readonly List<string> _waiting = [];

    public IReadOnlyList<string> Errors => Copy(_errors);

    public IReadOnlyList<string> Warnings => Copy(_warnings);

    /// <summary>Warnings that have a notice of their own.</summary>
    public IReadOnlyList<string> Known => Copy(_known);

    public IReadOnlyList<string> WaitingFor => Copy(_waiting);

    /// <summary>
    /// A mistake that only people can correct. The service does not start; when it already runs, whatever the check is about stays not ready.
    /// </summary>
    public void Error(string message) => Add(_errors, message);

    /// <summary>Something that people should see. It goes to <see cref="Notices"/>.</summary>
    public void Warning(string message) => Add(_warnings, message);

    /// <summary>
    /// Like <see cref="Warning"/>, for what the check has already put into <see cref="Notices"/>. That notice ends with the problem; one of the
    /// start would stay until the next start.
    /// </summary>
    public void KnownWarning(string message) => Add(_known, message);

    /// <summary>Something outside cannot be reached yet, so it could not be checked.</summary>
    public void Waiting(string message) => Add(_waiting, message);

    private void Add(List<string> list, string item)
    {
        lock (_lock) list.Add(item);
    }

    private List<string> Copy(List<string> list)
    {
        lock (_lock) return [.. list];
    }
}
