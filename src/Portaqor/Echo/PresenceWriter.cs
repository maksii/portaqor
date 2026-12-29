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

/// <summary>One open page of a viewer that may have set details.</summary>
internal readonly record struct ViewerPage(Viewer Viewer, Guid Page);

/// <summary>How long a contact counts for a key.</summary>
/// <param name="Until">By the clock of <see cref="TimeProvider.GetTimestamp"/>. 0 ends it at once.</param>
/// <param name="IsOpen">False when no page has the key open any more, and the time only waits for one that comes back.</param>
/// <param name="Extended">An opt-in long wait for navigation. Only applies when the last tab closes.</param>
internal readonly record struct Lease(long Until, bool IsOpen, bool Extended = false)
{
    public Lease With(Lease other)
    {
        if (Extended && other.IsOpen) return other;
        if (other.Extended && IsOpen) return this;
        return new(Math.Max(Until, other.Until), IsOpen || other.IsOpen, Extended || other.Extended);
    }
}

internal sealed partial class LiveStreams
{
    private static readonly TimeSpan PollLifetime = TimeSpan.FromSeconds(15);

    /// <summary>A hidden tab asks every 30 seconds, and browsers wake its timers once a minute.</summary>
    private static readonly TimeSpan HiddenPollLifetime = TimeSpan.FromSeconds(90);

    // A scope that announces changes keeps a contact for these times, because a page that comes back within them has never been away. Whoever reads the
    // count meanwhile must get the one that was announced, so the lease itself waits.

    /// <summary>The usual wait for a closed page, which the end of a tab is told in time after.</summary>
    public static readonly TimeSpan Closing = ScopeDefinition.DefaultLeave;

    /// <summary>After the ordinary end of a stream the page waits up to a second before the next one.</summary>
    private static readonly TimeSpan Renewing = TimeSpan.FromSeconds(3);

    /// <summary>After the end of an instance, or when another topic was refused, the page waits up to 5 seconds before it opens the next stream.</summary>
    public static readonly TimeSpan Moving = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The answer to a check that was slow. The contact counts meanwhile, or everybody would hear of a departure and an arrival. A lost instance is
    /// still told within 35 seconds.
    /// </summary>
    private static readonly TimeSpan Answering = TimeSpan.FromSeconds(2.5);

    private sealed class Polls
    {
        public Dictionary<Viewer, (long CheckedAt, long Until)> Grants { get; } = [];

        // A slow grant cannot restore presence after a newer refusal. A single time bounds memory even for many refused keys.
        public long? RefusedAt { get; set; }

        public long LastExpiry { get; set; }
    }

    private readonly Dictionary<(SiteRuntime Site, Guid Contact), Polls> _polls = [];
    private Dictionary<Viewer, Lease> _pending = [];

    /// <summary>Until when the details of a page last. Only that: what they are is written and read in the database, so any instance can take them.</summary>
    private Dictionary<ViewerPage, long> _pendingPages = [];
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
    /// <remarks><c>page</c>: For details, which belong to one tab. Passed on to the database and not kept, too.</remarks>
    /// <returns>Completes when the update is published, or immediately if the poll changed nothing.</returns>
    public Task PollPresence(
        CallState call, IReadOnlyDictionary<Question, TopicAnswer> answers, long askedAt, DateTimeOffset? expiresAt, bool isHidden = false, Guid? page = null)
    {
        if (call.Originator.ContactId is not { } contact) return Task.CompletedTask;
        var site = call.Site;
        lock (_lock)
        {
            if (_isStopping || _state is null) return Task.CompletedTask;
            var now = time.GetTimestamp();
            var until = askedAt + Ticks(isHidden ? HiddenPollLifetime : PollLifetime);
            var expiry = until;
            if (expiresAt is { } end) until = Math.Min(until, now + Ticks(end - time.GetUtcNow()));
            if (until <= now) return Task.CompletedTask;
            var polls = PollsFor((site, contact), answers);
            if (polls is null) return Task.CompletedTask;
            var window = new PollWindow(askedAt, now, until, expiry, isHidden);
            var changed = UpdatePolls(site, contact, polls, answers, window, page);
            if (changed is null) return Task.CompletedTask;
            var receiver = _receivers.GetValueOrDefault((site, OriginatorText.Of(call))) ?? new Receiver(site, call.Originator, null);
            PresenceChanged(receiver, current: changed);
            return _saved.Task;
        }
    }

    private Polls? PollsFor((SiteRuntime Site, Guid Contact) owner, IReadOnlyDictionary<Question, TopicAnswer> answers)
    {
        if (_polls.TryGetValue(owner, out var polls)) return polls;
        if (_polls.Count >= Limits.StreamsPerInstance || !answers.Keys.Any(key => key.Scope is { Presence: not PresenceMode.Off })) return null;
        _polls.Add(owner, polls = new Polls());
        return polls;
    }

    /// <summary>Until is capped by the token. Expiry keeps the refusal marker until older polls cannot come back.</summary>
    private readonly record struct PollWindow(long AskedAt, long Now, long Until, long Expiry, bool IsHidden);

    private Dictionary<Viewer, Lease>? UpdatePolls(SiteRuntime site, Guid contact, Polls polls,
        IReadOnlyDictionary<Question, TopicAnswer> answers, PollWindow window, Guid? page)
    {
        var active = answers.GetValueOrDefault(Question.AboutContact).Answer == ScopeAnswer.Allowed;
        var stale = polls.RefusedAt >= window.AskedAt;
        if (!active && !stale) polls.RefusedAt = window.AskedAt;
        var changed = RemoveOldGrants(polls, window, active);
        foreach (var (question, answer) in answers)
        {
            if (question.Scope is not { Presence: not PresenceMode.Off } scope) continue;
            polls.LastExpiry = Math.Max(polls.LastExpiry, window.Expiry);
            if (!active) continue;
            var viewer = new Viewer(site.Environment.Name, site.Name, scope.Name, question.Key.Value, contact);
            var allowed = answer.Answer == ScopeAnswer.Allowed;
            var until = PollDeadline(scope, window);
            if (!ChangeGrant(polls, viewer, window, until, allowed, stale)) continue;
            (changed ??= [])[viewer] = default;
            if (page is { } id && scope.Details is not null) QueuePage(viewer, id, allowed ? until : 0);
        }

        return changed;
    }

    private static Dictionary<Viewer, Lease>? RemoveOldGrants(Polls polls, PollWindow window, bool active)
    {
        Dictionary<Viewer, Lease>? changed = null;
        foreach (var row in polls.Grants)
        {
            if (row.Value.Until <= window.Now) polls.Grants.Remove(row.Key);
            else if (!active && row.Value.CheckedAt <= window.AskedAt)
            {
                polls.Grants.Remove(row.Key);
                (changed ??= [])[row.Key] = default;
            }
        }

        return changed;
    }

    private long PollDeadline(ScopeDefinition scope, PollWindow window)
    {
        var lifetime = window.IsHidden ? scope.HiddenPollLifetime : scope.PollLifetime;
        var until = Math.Min(window.Until, window.AskedAt + Ticks(lifetime));
        if (scope.Details is not null || scope.NeedsContinuity) until = Math.Min(until, window.AskedAt + Ticks(MostAge));
        return until;
    }

    private bool ChangeGrant(Polls polls, Viewer viewer, PollWindow window, long until, bool allowed, bool stale)
    {
        var known = polls.Grants.TryGetValue(viewer, out var previous);
        if (known && previous.CheckedAt > window.AskedAt) return false;
        if (!allowed)
        {
            if (!stale) polls.RefusedAt = window.AskedAt;
            return polls.Grants.Remove(viewer);
        }

        if (until <= window.Now || stale || (!known && polls.Grants.Count >= Limits.TopicsPerContact)) return false;
        polls.Grants[viewer] = (window.AskedAt, Math.Max(previous.Until, until));
        return true;
    }

    private void ExpirePolls(long now)
    {
        foreach (var row in _polls)
            if (row.Value.LastExpiry <= now) _polls.Remove(row.Key);
    }

    private static bool IsTracked(FollowedTopic topic) => !topic.IsAudience && topic.Question.Scope is { Presence: not PresenceMode.Off };

    private static bool HasDetails(FollowedTopic topic) => !topic.IsAudience && topic.Question.Scope is { Details: not null };

    private void TrackPresence(LiveStream stream)
    {
        if (!stream.Topics.Any(IsTracked)) return;
        stream.PresenceReady = _saved.Task;
        stream.AnnouncesPresence = stream.Topics.Any(topic => IsTracked(topic) && topic.Question.Scope is { AnnouncesPresence: true } or { NeedsContinuity: true });
        if (stream.Receiver.Originator.ContactId is not null && stream.Topics.Any(HasDetails)) stream.PageId = Guid.NewGuid();
        PresenceChanged(stream.Receiver);
    }

    /// <summary>
    /// Under the stream lock. Only this contact's tabs need to be inspected. Every tab with a current grant can extend
    /// the lease, but neither a closed tab nor a held contact or scope may keep it alive.
    /// </summary>
    private void PresenceChanged(Receiver receiver, LiveStream? removed = null, Dictionary<Viewer, Lease>? current = null)
    {
        if (receiver.Originator.ContactId is not { } contact) return;
        if (removed is not null) IncludeStream(removed, contact, true, current ??= []);
        foreach (var stream in receiver.Streams)
            if (stream.PresenceReady is not null) IncludeStream(stream, contact, false, current ??= []);

        if (current is null) return;
        var polls = _polls.GetValueOrDefault((receiver.Site, contact));
        foreach (var row in current)
        {
            var polled = polls?.Grants.GetValueOrDefault(row.Key).Until ?? 0;
            QueuePresence(row.Key, row.Value.With(new Lease(polled, polled > 0 && polled > time.GetTimestamp())));
        }

        _wake.TrySetResult();
    }

    private void IncludeStream(LiveStream stream, Guid contact, bool removed, Dictionary<Viewer, Lease> current)
    {
        var site = stream.Receiver.Site;
        var isKnown = stream.Topics.Any(topic => topic.Question == Question.AboutContact && topic is { HeldFrom: null, IsRefused: false });
        foreach (var topic in stream.Topics)
        {
            if (!IsTracked(topic)) continue;
            var scope = topic.Question.Scope!;
            var viewer = new Viewer(site.Environment.Name, site.Name, scope.Name, topic.Question.Key.Value, contact);
            var lease = isKnown && topic is { HeldFrom: null, IsRefused: false } ? LeaseOf(stream, removed, scope) : default;
            // A long wait for a conversation never keeps the page's details beyond the normal crash bound.
            if (stream.PageId is { } page && HasDetails(topic))
                QueuePage(viewer, page, lease.IsOpen ? lease.Until : Math.Min(lease.Until, time.GetTimestamp() + Ticks(MostAge)));
            current[viewer] = lease.With(current.GetValueOrDefault(viewer));
        }
    }

    private Lease LeaseOf(LiveStream stream, bool isRemoved, ScopeDefinition scope)
    {
        var isOpen = !isRemoved && !stream.HasEnded;
        if (!scope.AnnouncesPresence && !scope.NeedsContinuity)
            return isOpen ? new(Math.Min(stream.EndsAt, Math.Min(stream.ScopeDeadline, stream.CheckedAt + Ticks(_grantLifetime))), IsOpen: true) : default;
        if (!isOpen) return ClosedLease(stream.EndedBy, scope.LeaveAfter);

        var lifetime = scope.Details is null && !scope.NeedsContinuity ? _grantLifetime + Answering : _grantLifetime;
        var renew = scope.LeaveAfter > Renewing ? scope.LeaveAfter : Renewing;
        return new(Math.Min(stream.EndsAt + Ticks(renew), Math.Min(stream.ScopeDeadline, stream.CheckedAt + Ticks(lifetime))), IsOpen: true);
    }

    private Lease ClosedLease(Frame? endedBy, TimeSpan wait)
    {
        if (endedBy == Frame.EndOfTime && wait < Renewing) wait = Renewing;
        if ((endedBy == Frame.EndForRestart || endedBy == Frame.EndOfPermission) && wait < Moving) wait = Moving;
        // An extended navigation window is only for a page that disconnects, never a server-initiated end.
        if (endedBy is not null && wait > MostAge) wait = MostAge;
        return new(time.GetTimestamp() + Ticks(wait), IsOpen: false, Extended: wait > MostAge);
    }

    // A long outage must not accumulate unbounded keys from disconnected pages. Dropped grants refresh on the next check.
    private void QueuePresence(Viewer viewer, Lease lease)
    {
        if (_pending.Count < (long)Limits.StreamsPerInstance * Limits.TopicsPerStream || _pending.ContainsKey(viewer))
            _pending[viewer] = lease;
    }

    private void QueuePage(Viewer viewer, Guid page, long until)
    {
        var key = new ViewerPage(viewer, page);
        if (_pendingPages.Count < (long)Limits.StreamsPerInstance * Limits.TopicsPerStream || _pendingPages.ContainsKey(key)) _pendingPages[key] = until;
    }

    public Task WaitForPresenceAsync(CancellationToken cancellationToken)
    {
        lock (_lock) return _wake.Task.WaitAsync(cancellationToken);
    }

    public (Dictionary<Viewer, Lease> Rows, Dictionary<ViewerPage, long> Pages, TaskCompletionSource Saved) TakePresence()
    {
        lock (_lock)
        {
            var batch = (_pending, _pendingPages, _saved);
            _pending = [];
            _pendingPages = [];
            _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return batch;
        }
    }

    public void RetryPresence(Dictionary<Viewer, Lease> rows, Dictionary<ViewerPage, long> pages)
    {
        lock (_lock)
        {
            foreach (var row in pages)
                if (!_pendingPages.ContainsKey(row.Key)) QueuePage(row.Key.Viewer, row.Key.Page, row.Value);
            foreach (var row in rows)
                if (!_pending.ContainsKey(row.Key)) QueuePresence(row.Key, row.Value);
            _wake.TrySetResult();
        }
    }
}

/// <summary>Publish only changed grants, outside the stream lock. An instance never removes another instance's lease.</summary>
internal sealed partial class PresenceWriter(
    LiveStreams streams, Registrations registrations, PortaqorSettings settings, IDatabase database, IInstance instance, IChangeSignal signal, PresenceSweep sweep, TimeProvider time,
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

    /// <summary>
    /// For scopes that announce changes. An event is written for a key when a contact comes without a lease anywhere, or loses the last one, and once for
    /// all contacts of the statement. Under <see cref="Lock"/>, or two instances could each see the lease of the other and stay silent.
    /// </summary>
    private const string Announce = """
        WITH changes AS (
            SELECT * FROM unnest($2::text[], $3::text[], $4::text[], $5::text[], $6::uuid[], $7::interval[], $8::boolean[])
                c(environment, site, scope, scope_key, contact_id, remaining, is_open)
        ), gone AS (
            DELETE FROM portaqor.live_presence p USING changes c
             WHERE p.instance_id = $1 AND c.remaining <= interval '0'
               AND (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = (c.environment, c.site, c.scope, c.scope_key, c.contact_id)
         RETURNING p.environment, p.site, p.scope, p.scope_key, p.contact_id
        ), saved AS (
            INSERT INTO portaqor.live_presence (environment, site, scope, scope_key, contact_id, instance_id, since, viewer_id, expires_at)
            SELECT environment, site, scope, scope_key, contact_id, $1, coalesce(old.since, now()), coalesce(old.viewer_id, gen_random_uuid()), now() + remaining
              FROM changes c LEFT JOIN LATERAL (
                SELECT p.since, p.viewer_id FROM portaqor.live_presence p
                 WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = (c.environment, c.site, c.scope, c.scope_key, c.contact_id)
                   AND p.expires_at > now() ORDER BY p.since, p.viewer_id LIMIT 1) old ON true
             WHERE remaining > interval '0' AND (is_open OR EXISTS (
                SELECT 1 FROM portaqor.live_presence p
                 WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id, p.instance_id) = (c.environment, c.site, c.scope, c.scope_key, c.contact_id, $1)
                   AND p.expires_at > now()))
            ON CONFLICT (environment, site, scope, scope_key, contact_id, instance_id) DO UPDATE SET expires_at = excluded.expires_at, since = excluded.since, viewer_id = excluded.viewer_id
            RETURNING environment, site, scope, scope_key, contact_id
        ), changed AS (
            SELECT s.environment, s.site, s.scope, s.scope_key FROM saved s
             WHERE NOT EXISTS (
                SELECT 1 FROM portaqor.live_presence p
                 WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = (s.environment, s.site, s.scope, s.scope_key, s.contact_id)
                   AND p.expires_at > now())
            UNION
            SELECT g.environment, g.site, g.scope, g.scope_key FROM gone g
             WHERE NOT EXISTS (
                SELECT 1 FROM portaqor.live_presence p
                 WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id) = (g.environment, g.site, g.scope, g.scope_key, g.contact_id)
                   AND p.instance_id <> $1 AND p.expires_at > now())
        )
        INSERT INTO portaqor.event (environment, site, topic, kind, subject)
        SELECT environment, site, environment || '/' || site || '/scope/' || scope || '/' || scope_key, 'presence', scope FROM changed WHERE scope = ANY ($9)
        """;

    /// <summary>
    /// Only for pages that have set something. A refused page has no time left, and the sweep tells whoever still sees the contact. Never an insert, so
    /// nothing comes back that was erased.
    /// </summary>
    private const string Extend = """
        UPDATE portaqor.live_presence_detail d SET expires_at = now() + c.remaining
          FROM unnest($1::text[], $2::text[], $3::text[], $4::text[], $5::uuid[], $6::uuid[], $7::interval[])
               c (environment, site, scope, scope_key, contact_id, page_id, remaining)
         WHERE (d.environment, d.site, d.scope, d.scope_key, d.contact_id, d.page_id) = (c.environment, c.site, c.scope, c.scope_key, c.contact_id, c.page_id)
        """;

    // Announced contacts have a moment to appear on another instance. Its sweep, or the one of the next start, tells who did not.
    private const string Leave = """
        WITH kept AS (
            UPDATE portaqor.live_presence SET expires_at = now() + $3 WHERE instance_id = $1 AND scope = ANY ($2) AND expires_at > now()
        )
        DELETE FROM portaqor.live_presence WHERE instance_id = $1 AND scope <> ALL ($2)
        """;

    /// <summary>For everything that decides whether a lease was the first or the last one. The task <see cref="PresenceSweep"/> has the number.</summary>
    public const int Lock = 27;

    /// <summary>After an event. When everybody comes back at once, each event makes all pages of a key read, so an instance sends two in a second at most.</summary>
    private static readonly TimeSpan PauseAfterEvent = TimeSpan.FromMilliseconds(500);

    public static readonly string LockStatement = $"SELECT pg_advisory_xact_lock({AdvisoryLocks.Space}, {Lock})";

    public static NpgsqlBatchCommand TakeLock() => new(LockStatement);

    private readonly string[] _announcing = PresenceSweep.Announcing(registrations);

    private readonly string[] _continuous = [.. registrations.Scopes.Values.Where(scope => scope.AnnouncesPresence || scope.NeedsContinuity).Select(scope => scope.Name)];

    /// <summary>When the leases of closed tabs run out. The sweep then tells it at once, so the short wait can be as long as possible.</summary>
    private readonly Queue<long> _closings = [];
    private readonly ConversationDepartures _departures = new(registrations, database, time);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Workers.Api || registrations.Scopes.Values.All(scope => scope.Presence == PresenceMode.Off)) return;
        var touched = false;
        var failed = false;
        var announced = false;
        try
        {
            while (true)
            {
                await WaitAsync(stoppingToken);
                var pause = announced ? PauseAfterEvent : TimeSpan.FromMilliseconds(20);
                await Task.Delay(failed ? TimeSpan.FromSeconds(1) : pause, time, stoppingToken);
                var (rows, pages, saved) = streams.TakePresence();
                try
                {
                    touched = true;
                    announced = await PublishAsync(rows, pages, stoppingToken);
                    failed = false;
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    if (!failed) LogFailure(logger, redactor.Describe(exception));
                    failed = true;
                    streams.RetryPresence(rows, pages);
                }
                finally
                {
                    saved.TrySetResult();
                }
            }
        }
        finally
        {
            if (touched) await LeaveAsync();
        }
    }

    private async Task<bool> PublishAsync(Dictionary<Viewer, Lease> rows, Dictionary<ViewerPage, long> pages, CancellationToken cancellationToken)
    {
        var announced = false;
        foreach (var kind in rows.GroupBy(row => _continuous.Contains(row.Key.Scope)))
            foreach (var group in kind.Chunk(1000)) announced |= await WriteAsync(group, kind.Key, cancellationToken);
        foreach (var group in pages.Chunk(1000)) await ExtendAsync(group, cancellationToken);
        if (announced) signal.Ring(Hints.Event);
        if (IsClosingOver()) await sweep.RunBatchAsync(cancellationToken);
        await _departures.ExpireAsync(cancellationToken);
        return announced;
    }

    private async Task LeaveAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await using var connection = await database.OpenAsync(limit.Token);
            await using var command = new NpgsqlCommand(Leave, connection)
            {
                Parameters = { Parameters.Id(instance.Id), Parameters.Texts(_continuous), Parameters.Time(LiveStreams.Moving) },
            };
            await command.ExecuteNonQueryAsync(limit.Token);
        }
        catch (Exception exception)
        {
            LogFailure(logger, redactor.Describe(exception));
        }
    }

    /// <summary>Until something changes, or a closed tab has had its time.</summary>
    private async Task WaitAsync(CancellationToken cancellationToken)
    {
        var changes = streams.WaitForPresenceAsync(cancellationToken);
        var at = _closings.TryPeek(out var closing) ? Math.Min(closing, _departures.Next) : _departures.Next;
        if (at == long.MaxValue)
        {
            await changes;
            return;
        }

        var now = time.GetTimestamp();
        if (at <= now) return;
        try { await changes.WaitAsync(time.GetElapsedTime(now, at), time, cancellationToken); }
        catch (TimeoutException) { }
    }

    private bool IsClosingOver()
    {
        var isOver = false;
        while (_closings.TryPeek(out var at) && at <= time.GetTimestamp())
        {
            _closings.Dequeue();
            isOver = true;
        }

        return isOver;
    }

    /// <summary>True when it has written an event.</summary>
    private async Task<bool> WriteAsync(KeyValuePair<Viewer, Lease>[] group, bool isAnnounced, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var now = time.GetTimestamp();
        // One transaction and one round trip, so a slow instance does not hold the lock.
        await using var batch = new NpgsqlBatch(connection);
        if (isAnnounced) batch.BatchCommands.Add(TakeLock());
        var command = new NpgsqlBatchCommand(isAnnounced ? Announce : Save)
        {
            Parameters =
            {
                Parameters.Id(instance.Id),
                Parameters.Texts([.. group.Select(row => row.Key.Environment)]),
                Parameters.Texts([.. group.Select(row => row.Key.Site)]),
                Parameters.Texts([.. group.Select(row => row.Key.Scope)]),
                Parameters.Texts([.. group.Select(row => row.Key.Key)]),
                new NpgsqlParameter<Guid[]> { TypedValue = [.. group.Select(row => row.Key.Contact)] },
                new NpgsqlParameter<TimeSpan[]> { TypedValue = [.. group.Select(row => row.Value.Until > now ? time.GetElapsedTime(now, row.Value.Until) : TimeSpan.Zero)] },
            },
        };
        if (isAnnounced)
        {
            command.Parameters.Add(new NpgsqlParameter<bool[]> { TypedValue = [.. group.Select(row => row.Value.IsOpen)] });
            command.Parameters.Add(Parameters.Texts(_announcing));
        }
        batch.BatchCommands.Add(command);
        if (isAnnounced) _departures.AddImmediate(batch, group, now);
        await batch.ExecuteNonQueryAsync(cancellationToken);
        if (isAnnounced) _departures.Schedule(group, now);
        var closing = isAnnounced ? group.Where(row => !row.Value.IsOpen && row.Value.Until > now && time.GetElapsedTime(now, row.Value.Until) <= LiveStreams.Closing).Select(row => row.Value.Until).DefaultIfEmpty().Max() : 0;
        // PostgreSQL has counted from a moment before this one, so then every one of these leases is over.
        if (closing > 0) _closings.Enqueue(time.GetTimestamp() + closing - now);
        return isAnnounced && command.RecordsAffected > 0;
    }

    private async Task ExtendAsync(KeyValuePair<ViewerPage, long>[] group, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var now = time.GetTimestamp();
        await using var command = new NpgsqlCommand(Extend, connection)
        {
            Parameters =
            {
                Parameters.Texts([.. group.Select(row => row.Key.Viewer.Environment)]),
                Parameters.Texts([.. group.Select(row => row.Key.Viewer.Site)]),
                Parameters.Texts([.. group.Select(row => row.Key.Viewer.Scope)]),
                Parameters.Texts([.. group.Select(row => row.Key.Viewer.Key)]),
                new NpgsqlParameter<Guid[]> { TypedValue = [.. group.Select(row => row.Key.Viewer.Contact)] },
                new NpgsqlParameter<Guid[]> { TypedValue = [.. group.Select(row => row.Key.Page)] },
                new NpgsqlParameter<TimeSpan[]> { TypedValue = [.. group.Select(row => row.Value > now ? time.GetElapsedTime(now, row.Value) : TimeSpan.Zero)] },
            },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Presence could not be updated. Leases expire automatically. {Error}")]
    private static partial void LogFailure(ILogger logger, string error);
}
