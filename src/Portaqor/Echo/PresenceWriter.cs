using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.Threshold;

namespace Portaqor.Echo;

internal readonly record struct Viewer(string Environment, string Site, string Scope, string Key, Guid Contact);

internal sealed partial class LiveStreams
{
    private static readonly TimeSpan PollLifetime = TimeSpan.FromSeconds(15);

    private sealed class Polls
    {
        public Dictionary<Viewer, (long CheckedAt, long Until)> Grants { get; } = [];

        // A slow grant cannot restore presence after a newer refusal. A single time bounds memory even for many refused keys.
        public long? RefusedAt { get; set; }

        public long LastExpiry { get; set; }
    }

    private readonly Dictionary<(SiteRuntime Site, Guid Contact), Polls> _polls = [];
    private Dictionary<Viewer, long> _pending = [];
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _saved = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A slow database must not block opening the stream or receiving events by polling.</summary>
    public static async Task WaitForPublicationAsync(Task? saved, CancellationToken cancellationToken)
    {
        if (saved is not { IsCompleted: false }) return;
        try { await saved.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken); }
        catch (TimeoutException) { }
    }

    /// <summary>Coalesce polling tabs on this instance. Never retain a client-issued tab ID or count ad hoc event reads.</summary>
    public Task? PollPresence(CallState call, IReadOnlyDictionary<Question, TopicAnswer> answers, long askedAt, DateTimeOffset? expiresAt)
    {
        if (call.Originator.ContactId is not { } contact) return null;
        var site = call.Site;
        lock (_lock)
        {
            if (_isStopping || _state is null) return null;
            var now = time.GetTimestamp();
            var until = askedAt + Ticks(PollLifetime);
            if (expiresAt is { } expiry) until = Math.Min(until, now + Ticks(expiry - time.GetUtcNow()));
            if (until <= now) return null;
            var active = answers.GetValueOrDefault(Question.AboutContact).Answer == ScopeAnswer.Allowed;
            var owner = (site, contact);
            if (!_polls.TryGetValue(owner, out var polls))
            {
                if (_polls.Count >= Limits.StreamsPerInstance || !answers.Keys.Any(key => key.Scope is { Presence: not PresenceMode.Off })) return null;
                _polls.Add(owner, polls = new Polls());
            }

            Dictionary<Viewer, long>? changed = null;
            var stale = polls.RefusedAt >= askedAt;
            if (!active && !stale) polls.RefusedAt = askedAt;
            foreach (var row in polls.Grants)
            {
                if (row.Value.Until <= now) polls.Grants.Remove(row.Key);
                else if (!active && row.Value.CheckedAt <= askedAt)
                {
                    polls.Grants.Remove(row.Key);
                    (changed ??= [])[row.Key] = 0;
                }
            }

            foreach (var (question, answer) in answers)
            {
                if (question.Scope is not { Presence: not PresenceMode.Off } scope) continue;
                polls.LastExpiry = Math.Max(polls.LastExpiry, askedAt + Ticks(PollLifetime));
                if (!active) continue;
                var viewer = new Viewer(site.Environment.Name, site.Name, scope.Name, question.Key.Value, contact);
                if (polls.Grants.TryGetValue(viewer, out var previous) && previous.CheckedAt > askedAt) continue;
                if (answer.Answer == ScopeAnswer.Allowed)
                {
                    if (stale || (polls.Grants.Count >= Limits.TopicsPerContact && !polls.Grants.ContainsKey(viewer))) continue;
                    polls.Grants[viewer] = (askedAt, Math.Max(previous.Until, until));
                }
                else
                {
                    if (!stale) polls.RefusedAt = askedAt;
                    if (!polls.Grants.Remove(viewer)) continue;
                }

                (changed ??= [])[viewer] = 0;
            }

            if (changed is null) return null;
            var receiver = _receivers.GetValueOrDefault((site, OriginatorText.Of(call))) ?? new Receiver(site, call.Originator, null);
            PresenceChanged(receiver, current: changed);
            return _saved.Task;
        }
    }

    private void ExpirePolls(long now)
    {
        foreach (var row in _polls)
            if (row.Value.LastExpiry <= now) _polls.Remove(row.Key);
    }

    private static bool IsTracked(FollowedTopic topic) => !topic.IsAudience && topic.Question.Scope is { Presence: not PresenceMode.Off };

    private void TrackPresence(LiveStream stream)
    {
        if (!stream.Topics.Any(IsTracked)) return;
        stream.PresenceReady = _saved.Task;
        PresenceChanged(stream.Receiver);
    }

    /// <summary>
    /// Under the stream lock. Only this contact's tabs need to be inspected. Every tab with a current grant can extend
    /// the lease, but neither a closed tab nor a held contact or scope may keep it alive.
    /// </summary>
    private void PresenceChanged(Receiver receiver, LiveStream? removed = null, Dictionary<Viewer, long>? current = null)
    {
        if (receiver.Originator.ContactId is not { } contact) return;
        if (removed is not null) Include(removed, 0);
        foreach (var stream in receiver.Streams)
        {
            if (stream.PresenceReady is null) continue;
            var until = !stream.HasEnded && stream.Topics.Any(topic => topic.Question == Question.AboutContact && topic.HeldFrom is null)
                ? Math.Min(stream.EndsAt, receiver.AnsweredAt + Ticks(MostAge)) : 0;
            Include(stream, until);
        }

        if (current is null) return;
        var polls = _polls.GetValueOrDefault((receiver.Site, contact));
        foreach (var row in current) QueuePresence(row.Key, Math.Max(row.Value, polls?.Grants.GetValueOrDefault(row.Key).Until ?? 0));
        _wake.TrySetResult();

        void Include(LiveStream stream, long until)
        {
            var site = receiver.Site;
            current ??= [];
            foreach (var topic in stream.Topics)
            {
                if (!IsTracked(topic)) continue;
                var viewer = new Viewer(site.Environment.Name, site.Name, topic.Question.Scope!.Name, topic.Question.Key.Value, contact);
                current[viewer] = Math.Max(topic.HeldFrom is null ? until : 0, current.GetValueOrDefault(viewer));
            }
        }
    }

    // A long outage must not accumulate unbounded keys from disconnected pages. Dropped grants refresh on the next check.
    private void QueuePresence(Viewer viewer, long until)
    {
        if (_pending.Count < (long)Limits.StreamsPerInstance * Limits.TopicsPerStream || _pending.ContainsKey(viewer))
            _pending[viewer] = until;
    }

    public Task WaitForPresenceAsync(CancellationToken cancellationToken)
    {
        lock (_lock) return _wake.Task.WaitAsync(cancellationToken);
    }

    public (Dictionary<Viewer, long> Rows, TaskCompletionSource Saved) TakePresence()
    {
        lock (_lock)
        {
            var batch = (_pending, _saved);
            _pending = [];
            _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return batch;
        }
    }

    public void RetryPresence(Dictionary<Viewer, long> rows)
    {
        lock (_lock)
        {
            foreach (var row in rows)
                if (!_pending.ContainsKey(row.Key)) QueuePresence(row.Key, row.Value);
            _wake.TrySetResult();
        }
    }
}

/// <summary>Publish only changed grants, outside the stream lock. An instance never removes another instance's lease.</summary>
internal sealed partial class PresenceWriter(
    LiveStreams streams, Registrations registrations, PortaqorSettings settings, IDatabase database, IInstance instance, TimeProvider time,
    ILogger<PresenceWriter> logger, IRedactor redactor) : BackgroundService
{
    private const string Save = """
        WITH changes AS (
            SELECT * FROM unnest($2::text[], $3::text[], $4::text[], $5::text[], $6::uuid[], $7::interval[])
                c(environment, site, scope, scope_key, contact_id, remaining)
        ), gone AS (
            DELETE FROM portaqor.live_presence p USING changes c
             WHERE p.instance_id = $1 AND c.remaining <= interval '0'
               AND (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = (c.environment, c.site, c.scope, c.scope_key, c.contact_id)
        )
        INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, expires_at)
        SELECT environment, site, scope, scope_key, contact_id, $1, now() + remaining FROM changes WHERE remaining > interval '0'
        ON CONFLICT (environment, site, scope, scope_key, contact_id, instance_id) DO UPDATE SET expires_at = excluded.expires_at
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Workers.Api || registrations.Scopes.Values.All(scope => scope.Presence == PresenceMode.Off)) return;
        var touched = false;
        var failed = false;
        try
        {
            while (true)
            {
                await streams.WaitForPresenceAsync(stoppingToken);
                await Task.Delay(failed ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(20), time, stoppingToken);
                var (rows, saved) = streams.TakePresence();
                try
                {
                    touched = true;
                    foreach (var group in rows.Chunk(1000)) await WriteAsync(group, stoppingToken);
                    failed = false;
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    if (!failed) LogFailure(logger, redactor.Describe(exception));
                    failed = true;
                    streams.RetryPresence(rows);
                }
                finally
                {
                    saved.TrySetResult();
                }
            }
        }
        finally
        {
            if (touched)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await using var connection = await database.OpenAsync(limit.Token);
                    await using var command = new NpgsqlCommand("DELETE FROM portaqor.live_presence WHERE instance_id = $1", connection)
                    {
                        Parameters = { Parameters.Id(instance.Id) },
                    };
                    await command.ExecuteNonQueryAsync(limit.Token);
                }
                catch (Exception exception)
                {
                    LogFailure(logger, redactor.Describe(exception));
                }
            }
        }
    }

    private async Task WriteAsync(KeyValuePair<Viewer, long>[] group, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var now = time.GetTimestamp();
        await using var command = new NpgsqlCommand(Save, connection)
        {
            Parameters =
            {
                Parameters.Id(instance.Id),
                Parameters.Texts([.. group.Select(row => row.Key.Environment)]),
                Parameters.Texts([.. group.Select(row => row.Key.Site)]),
                Parameters.Texts([.. group.Select(row => row.Key.Scope)]),
                Parameters.Texts([.. group.Select(row => row.Key.Key)]),
                new NpgsqlParameter<Guid[]> { TypedValue = [.. group.Select(row => row.Key.Contact)] },
                new NpgsqlParameter<TimeSpan[]> { TypedValue = [.. group.Select(row => row.Value > now ? time.GetElapsedTime(now, row.Value) : TimeSpan.Zero)] },
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Presence could not be updated. Leases expire automatically. {Error}")]
    private static partial void LogFailure(ILogger logger, string error);
}
