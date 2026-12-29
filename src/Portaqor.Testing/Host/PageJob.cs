using System.Text.Json;

namespace Portaqor.Testing;

/// <summary>State of a job as a page sees it.</summary>
public enum JobState
{
    /// <summary>It waits for a worker.</summary>
    Queued,

    /// <summary>A worker runs it.</summary>
    Running,

    /// <summary>It waits for an answer or a time.</summary>
    Waiting,

    /// <summary>Everything is done.</summary>
    Succeeded,

    /// <summary>It is done, and some items failed.</summary>
    PartlySucceeded,

    /// <summary>It gave up.</summary>
    Failed,

    /// <summary>Somebody cancelled it.</summary>
    Cancelled,

    /// <summary>Its originator lost the access.</summary>
    Denied,
}

/// <summary>A job that a page started. Made by <see cref="PageClient"/>.</summary>
public sealed class PageJob
{
    private readonly PageClient _page;
    private readonly string? _key;

    internal PageJob(PageClient page, Guid id, string? key) => (_page, Id, _key) = (page, id, key);

    /// <summary>ID of the job.</summary>
    public Guid Id { get; }

    /// <summary>What the page gets when it asks for the job, with members such as <c>state</c>, <c>result</c>, <c>waitingFor</c> and <c>can</c>.</summary>
    /// <exception cref="PageException">The host refused it.</exception>
    public async Task<JsonElement> ReadAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _page.SendAsync(HttpMethod.Get, $"jobs/{Id:D}", null, null, _key, false, cancellationToken);
        return JsonElement.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
    }

    /// <summary>
    /// Waits until the job is in a state. It reads the state from the database, so it uses up nothing of the limits of the contact.
    /// </summary>
    /// <exception cref="PortaqorTestException">The job ended in another state. The message has what a page would see.</exception>
    /// <exception cref="OperationCanceledException">Your token ended the wait.</exception>
    public async Task WaitAsync(JobState state, CancellationToken cancellationToken)
    {
        while (true)
        {
            await using var command = _page.Host.Database.CreateCommand("SELECT state FROM portaqor.job WHERE id = $1");
            command.Parameters.AddWithValue(Id);
            var text = await command.ExecuteScalarAsync(cancellationToken) as string ?? throw new PortaqorTestException($"The job {Id} is not in the database.");
            var now = Enum.Parse<JobState>(text.Replace("_", "", StringComparison.Ordinal), ignoreCase: true);
            if (now == state) return;
            if (now >= JobState.Succeeded) throw new PortaqorTestException($"The job was to be {state} and is {now}. {await ReadAsync(cancellationToken)}");
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    /// <summary>Waits until the job has succeeded and returns its result.</summary>
    /// <exception cref="PortaqorTestException">The job ended in another state.</exception>
    public async Task<TResult> ResultAsync<TResult>(CancellationToken cancellationToken)
    {
        await WaitAsync(JobState.Succeeded, cancellationToken);
        var job = await ReadAsync(cancellationToken);
        return ReadResult<TResult>(job);
    }

    internal static TResult ReadResult<TResult>(JsonElement job) =>
        job.TryGetProperty("result", out var result) ? PageClient.Read<TResult>(result) : PageClient.Read<TResult>([]);

    /// <summary>Answers a job that waits.</summary>
    /// <param name="input">Name of the registered input.</param>
    /// <param name="value">Its type, or an anonymous object with the same members.</param>
    /// <param name="cancellationToken">Ends the request.</param>
    /// <exception cref="PageException">The host refused it.</exception>
    public async Task SendAsync(string input, object value, CancellationToken cancellationToken = default)
    {
        using var _ = await _page.SendAsync(HttpMethod.Post, $"jobs/{Id:D}/input", new { name = input, value }, PageClient.NewKey(), _key, false, cancellationToken);
    }

    /// <summary>
    /// Whether the page shows its button: <c>can.cancel</c>. False when this contact may not cancel the job, after a cancellation, after
    /// <c>DisallowCancelAsync</c> and at the end. Null when Dataverse gave no answer about the rule.
    /// </summary>
    /// <exception cref="PageException">The host refused it.</exception>
    public async Task<bool?> CanCancelAsync(CancellationToken cancellationToken = default) =>
        (await ReadAsync(cancellationToken)).TryGetProperty("can", out var can) ? can.GetProperty("cancel").GetBoolean() : null;

    /// <summary>Asks the job to stop. <see cref="WaitAsync"/> tells when it has.</summary>
    /// <exception cref="PageException">The host refused it.</exception>
    public async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await _page.SendAsync(HttpMethod.Post, $"jobs/{Id:D}/cancel", new { }, PageClient.NewKey(), _key, false, cancellationToken);
    }

    /// <summary>Follows the job. Its events have the name <c>job</c>.</summary>
    /// <exception cref="PageException">The host refused the stream.</exception>
    public Task<LiveUpdates> FollowAsync(CancellationToken cancellationToken = default) => _page.OpenAsync(new { jobs = new[] { Id } }, _key, cancellationToken);
}
