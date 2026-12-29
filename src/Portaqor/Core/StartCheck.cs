namespace Portaqor;

/// <summary>
/// A check of the host that belongs to the start, for example of its own options. Register it with <see cref="PortaqorBuilder.StartCheck{TCheck}()"/>. It
/// must not change anything, because the command <c>check</c> runs it too.
/// </summary>
public interface IStartCheck
{
    /// <summary>
    /// Reports what it finds. An exception counts as an error, and <see cref="ErrorCode.Unavailable"/> or no answer within its timeout (30 seconds by default) as waiting.
    /// </summary>
    Task CheckAsync(StartCheckReport report, CancellationToken cancellationToken);
}

/// <summary>What a check of the host found. Never put a secret or personal data into a text: it goes to the log and to the staff page. Safe for concurrent use.</summary>
public sealed class StartCheckReport
{
    private readonly Lock _lock = new();
    private readonly List<string> _errors = [];
    private readonly List<string> _warnings = [];
    private readonly List<string> _waiting = [];

    /// <summary>What <see cref="Error"/> got.</summary>
    public IReadOnlyList<string> Errors => Copy(_errors);

    /// <summary>What <see cref="Warning"/> got.</summary>
    public IReadOnlyList<string> Warnings => Copy(_warnings);

    /// <summary>What <see cref="Waiting"/> got.</summary>
    public IReadOnlyList<string> WaitingFor => Copy(_waiting);

    /// <summary>A mistake that only people can correct. The service does not start.</summary>
    public void Error(string message) => Add(_errors, message);

    /// <summary>Something that people should see. The service starts.</summary>
    public void Warning(string message) => Add(_warnings, message);

    /// <summary>
    /// Something outside cannot be reached yet. The process starts, but it serves no calls and is not ready until the check no longer reports this. It
    /// runs again every five seconds.
    /// </summary>
    public void Waiting(string message) => Add(_waiting, message);

    private void Add(List<string> list, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        lock (_lock) list.Add(message);
    }

    private List<string> Copy(List<string> list)
    {
        lock (_lock) return [.. list];
    }
}
