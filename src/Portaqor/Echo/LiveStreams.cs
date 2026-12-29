using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Scry;
using Portaqor.Threshold;

namespace Portaqor.Echo;

/// <summary>What a page that opens a stream, or asks once, can rely on.</summary>
/// <param name="Mark">Names the history of the positions.</param>
/// <param name="Position">Every event up to here can be read from the database, and every later one will be delivered.</param>
/// <param name="IsDelayed">Events are late at the moment.</param>
internal sealed record EventState(string Mark, EventPosition Position, bool IsDelayed);

/// <summary>
/// All open streams of this instance: their limits, their topics, and the delivery of events. Singleton, safe for concurrent use. One lock protects
/// everything, and nothing waits while it is held.
/// </summary>
internal sealed partial class LiveStreams(PortaqorSettings settings, SiteRegistry sites, IRedactor redactor, TimeProvider time, ILogger<LiveStreams> logger, AccessFacts? facts = null)
{
    /// <summary>
    /// A stream is checked this often, so that the check ends before <see cref="MostAge"/>.
    /// </summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(28);

    /// <summary>
    /// The same where pages hear who comes and goes. A slow answer has then more time before the contact counts as gone.
    /// </summary>
    private static readonly TimeSpan CheckAnnouncedEvery = TimeSpan.FromSeconds(25);

    /// <summary>The same where they have details, whose leases have no time beyond <see cref="MostAge"/>: they must be gone 30 seconds after a crash.</summary>
    private static readonly TimeSpan CheckDetailedEvery = TimeSpan.FromSeconds(22.5);

    /// <summary>
    /// Default grants last this long after their check. The default facts are at most as old, so access ends within 60 seconds.
    /// A scope may choose its own age and interval. The contact must still pass this often.
    /// </summary>
    public static readonly TimeSpan MostAge = TimeSpan.FromSeconds(30);

    // Every schedule has the same two seconds for an answer to arrive before delivery pauses.
    private static readonly TimeSpan Grace = MostAge - CheckEvery;
    private readonly TimeSpan _grantLifetime = settings.Live.RecheckEvery + Grace;

    /// <summary>When the last answer was that nobody knows. The events then wait for the next one.</summary>
    private static readonly TimeSpan CheckAgain = TimeSpan.FromSeconds(10);

    /// <summary>Seconds between two signs of life of one stream.</summary>
    public const int BeatEvery = 15;

    /// <summary>
    /// After this many deliveries the reader pauses. Thousands of streams that wake up at once would slow down every other call, and a
    /// stream gets time to write before its queue is full.
    /// </summary>
    private const int Slice = 100;

    private static readonly TimeSpan SlicePause = TimeSpan.FromMilliseconds(5);

    private readonly Lock _lock = new();
    private readonly HashSet<LiveStream> _streams = [];
    private readonly Dictionary<SiteRuntime, (int Streams, int Contacts)> _bySite = [];
    private readonly Dictionary<IPAddress, int> _byAddress = [];
    private int _visitors;
    private readonly Dictionary<(SiteRuntime Site, string Originator), Receiver> _receivers = [];
    private readonly Dictionary<string, List<LiveStream>> _topics = new(StringComparer.Ordinal);
    private EventState? _state;
    private bool _isStopping;
    private int _beat;
    private int _delivered;
    private long? _sliceDue;
    private bool _yielded;

    private LiveSettings Limits => settings.Live;

    /// <summary>Null until the reader has found its start.</summary>
    public EventState? State
    {
        get
        {
            lock (_lock) return _state;
        }
    }

    public int Count
    {
        get
        {
            lock (_lock) return _streams.Count;
        }
    }

    /// <summary>Open streams and their signed-in receivers. One contact counts once per site even with several tabs. Null before the start and at the end.</summary>
    public LiveUsage? Usage()
    {
        lock (_lock)
        {
            if (_state is null || _isStopping) return null;
            return new LiveUsage(
                _streams.Count, Limits.StreamsPerInstance, _state.IsDelayed,
                [.. _bySite.Where(entry => entry.Value.Streams > 0).Select(entry => new SiteUsage(entry.Key.Environment.Name, entry.Key.Name, entry.Value.Streams, entry.Value.Contacts))]);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Pages
    // ---------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes a place for a stream, before any query. <see cref="ErrorCode.Limited"/> when the caller has too many, and
    /// <see cref="ErrorCode.Unavailable"/> when the instance has.
    /// </summary>
    public LiveStream Open(HttpContext http, CallState call, IReadOnlyList<FollowedTopic> topics, DateTimeOffset? expiresAt, bool notices = false)
    {
        var visitor = call.IsPublic ? VisitorAddress.Of(call) : null;
        var lifetime = expiresAt - time.GetUtcNow() is { } rest && rest < Limits.StreamDuration ? rest : Limits.StreamDuration;
        lock (_lock)
        {
            if (_isStopping || _state is null) throw Refuse(ErrorCode.Unavailable, "The instance is starting or stopping.");
            ThrowIfFull(call.Site, visitor);
            var key = (call.Site, OriginatorText.Of(call));
            if (!_receivers.TryGetValue(key, out var receiver)) receiver = new Receiver(call.Site, call.Originator, call.Start.VisitorKeyHash);
            CheckReceiverLimits(receiver, topics);

            var now = time.GetTimestamp();
            if (receiver.Streams.Count == 0)
            {
                _receivers.Add(key, receiver);
                // After a restart all pages come at once. Their checks are spread over the whole time.
                receiver.CheckAt = now + Ticks(Limits.RecheckEvery * Random.Shared.NextDouble());
            }

            var stream = new LiveStream(this, http, receiver, topics, visitor)
            {
                Notices = notices && call.Originator.ContactId.HasValue,
                CheckedAt = now,
                EndsAt = now + Ticks(lifetime),
                Beat = _streams.Count % BeatEvery,
            };
            receiver.Streams.Add(stream);
            _streams.Add(stream);
            var (streams, contacts) = _bySite.GetValueOrDefault(call.Site);
            if (receiver.Streams.Count == 1 && receiver.Originator.ContactId.HasValue) contacts++;
            _bySite[call.Site] = (streams + 1, contacts);
            if (visitor is not null)
            {
                _visitors++;
                _byAddress[visitor] = _byAddress.GetValueOrDefault(visitor) + 1;
            }

            LiveMetrics.Streams.Add(1, LiveMetrics.TagsOf(call.Site));
            return stream;
        }
    }

    /// <summary>
    /// Starts the delivery with the first answers. The page gets everything after its last position, or everything from now on.
    /// </summary>
    /// <param name="stream">From <see cref="Open"/>.</param>
    /// <param name="answers">One for each topic. Refused topics leave the stream.</param>
    /// <param name="after">The position as the page sent it.</param>
    /// <param name="refused">Places in the request of the page.</param>
    /// <returns>What the page gets at once.</returns>
    public IReadOnlyList<Frame> Begin(LiveStream stream, IReadOnlyDictionary<Question, TopicAnswer> answers, string? after, IReadOnlyList<int> refused)
    {
        lock (_lock)
        {
            var (mark, now, isDelayed) = _state!;
            var isLost = !EventPosition.TryRead(after, mark, out var position) && after is not null;
            var from = position ?? now;
            stream.Topics = [.. stream.Topics.Where(topic => answers[topic.Question].Answer is not ScopeAnswer.Refused)];
            foreach (var topic in stream.Topics) topic.HeldFrom = from;
            stream.HasBegun = true;
            // A slow opening can outlast the token or the first grant. Keep topics held until the watch ends or checks the stream.
            var openedAt = time.GetTimestamp();
            if (openedAt < stream.EndsAt && !Expired(stream, openedAt)) Apply(stream, answers, isFirst: true);
            TrackPresence(stream);
            if (isDelayed) Send(stream, Frame.Delayed);
            if (stream.Topics.Count == 0) End(stream, Frame.EndOfPermission);
            if (_isStopping) End(stream, Frame.EndForRestart);
            // A shared check can start while this tab is opening and miss it. Keep the tab's own deadline,
            // or ask again at once if an opening rule could not answer.
            var next = IsOpen(answers) ? time.GetTimestamp() : stream.CheckedAt + Ticks(EveryOf(stream.Receiver));
            stream.Receiver.CheckAt = Math.Min(stream.Receiver.CheckAt, next);
            var ready = Frame.Ready(mark, from, refused, stream.PresenceReady is not null && stream.Receiver.Originator.ContactId is not null, stream.PageId,
                stream.Topics.Any(topic => topic is { Question.Scope.Shown: not null, HeldFrom: null }));
            return isLost ? [ready, Frame.Lost(mark, from)] : [ready];
        }
    }

    /// <summary>Frees the place at once.</summary>
    public void Remove(LiveStream stream)
    {
        lock (_lock)
        {
            if (!_streams.Remove(stream)) return;
            foreach (var topic in stream.Topics) Unfollow(stream, topic);
            var receiver = stream.Receiver;
            receiver.Streams.Remove(stream);
            if (stream.PresenceReady is not null) PresenceChanged(receiver, stream);
            if (receiver.Streams.Count == 0) _receivers.Remove((receiver.Site, OriginatorText.Of(receiver.Originator, receiver.VisitorKeyHash)));
            var (streams, contacts) = _bySite[receiver.Site];
            if (receiver.Streams.Count == 0 && receiver.Originator.ContactId.HasValue) contacts--;
            _bySite[receiver.Site] = (streams - 1, contacts);
            if (stream.Visitor is { } visitor)
            {
                _visitors--;
                if (--_byAddress[visitor] == 0) _byAddress.Remove(visitor);
            }
        }

        LiveMetrics.Streams.Add(-1, LiveMetrics.TagsOf(stream.Receiver.Site));
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Reader
    // ---------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The reader has found its start, or a new history after a restore or a failover. Then nobody can tell what the open pages missed.
    /// </summary>
    public async Task RestartAsync(string mark, EventPosition position, CancellationToken cancellationToken)
    {
        LiveStream[] receivers;
        lock (_lock)
        {
            _state = new EventState(mark, position, _state?.IsDelayed ?? false);
            receivers = Begun();
            foreach (var stream in receivers)
            {
                if (stream.Topics.All(topic => topic.HeldFrom is null)) continue;
                foreach (var topic in stream.Topics.Where(topic => topic.HeldFrom is not null)) topic.HeldFrom = position;
                Send(stream, CatchUpOf(stream, [], position));
            }
        }

        await SendAsync(receivers, Frame.Lost(mark, position), cancellationToken);
        lock (_lock)
        {
            foreach (var stream in receivers)
            {
                foreach (var topic in stream.Topics) topic.NeedsList = topic.Question.Scope?.Shown is not null;
                if (ListsOf(stream.Topics.Where(topic => topic.HeldFrom is null)) is { Length: > 0 } lists) Send(stream, CatchUpOf(stream, [], position, lists: lists));
            }
        }
    }

    /// <summary>Sends events to the streams that follow their topics, in their order.</summary>
    public async Task DeliverAsync(IReadOnlyList<StoredEvent> events, CancellationToken cancellationToken)
    {
        foreach (var stored in events)
        {
            LiveStream[] receivers;
            string mark;
            lock (_lock)
            {
                var followers = _topics.GetValueOrDefault(stored.Topic);
                if (followers is not null) CheckGrants(followers);

                // Whoever follows the topic from now on gets this event from the database, or sees its effect in the current state.
                _state = _state! with { Position = stored.Position };
                mark = _state.Mark;
                if (followers is null or { Count: 0 }) continue;
                receivers = Recipients(stored, followers);
            }

            if (receivers.Length == 0) continue;
            // The followers of a topic are all of one portal.
            LiveMetrics.Delay.Record(stored.Age.TotalSeconds, LiveMetrics.TagsOf(receivers[0].Receiver.Site));
            if (Frame.Of(stored, mark, logger, redactor) is { } frame) await SendAsync(receivers, frame, cancellationToken);
        }
    }

    private void CheckGrants(List<LiveStream> followers)
    {
        // A late tick must not extend a grant. Hold removes this stream from the list and saves the position BEFORE this event.
        var now = time.GetTimestamp();
        for (var index = followers.Count - 1; index >= 0; index--)
        {
            var stream = followers[index];
            if (now >= stream.EndsAt) End(stream, Frame.EndOfTime);
            else if (Expired(stream, now)) Hold(stream);
        }
    }

    private static LiveStream[] Recipients(StoredEvent stored, List<LiveStream> followers)
    {
        var interested = stored.Kind == EventKinds.Notice ? followers.Where(stream => stream.Notices) : followers;
        if (stored.ContactsOnly) interested = interested.Where(stream => stream.Receiver.Originator.ContactId.HasValue);
        return stored.RecipientFilter switch
        {
            EventKinds.Audience => stored.Audience is { } audience ? [.. interested.Where(audience.Recipients.Includes)] : [],
            EventKinds.Others or EventKinds.Self => [.. interested.Where(stream => stored.ContactId is { } sender && stream.Receiver.Originator.ContactId is { } contact
                && (stored.RecipientFilter == EventKinds.Self ? contact == sender : contact != sender))],
            _ => [.. interested],
        };
    }

    /// <summary>Validate the current grant for an audience event immediately before writing live or replayed data.</summary>
    public bool MayWrite(LiveStream stream, AudienceRecipients audience)
    {
        lock (_lock)
        {
            var now = time.GetTimestamp();
            if (now >= stream.EndsAt || Expired(stream, now) || !audience.Includes(stream)) return false;
            for (var i = 0; i < stream.Topics.Count; i++)
            {
                var topic = stream.Topics[i];
                if (topic.HeldFrom is null && Array.IndexOf(topic.Addresses, audience.Topic) >= 0) return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Events are late, or no longer. While they are, pages ask for their state by themselves; the next <c>ready</c> ends that.
    /// </summary>
    public async Task SetDelayedAsync(bool isDelayed, CancellationToken cancellationToken)
    {
        LiveStream[] receivers;
        EventState state;
        lock (_lock)
        {
            if (_state is null || _state.IsDelayed == isDelayed) return;
            _state = state = _state with { IsDelayed = isDelayed };
            receivers = Begun();
        }

        if (isDelayed) EchoLog.Delayed(logger, (int)EventReader.MostDelay.TotalSeconds);
        else EchoLog.InTime(logger);
        await SendAsync(receivers, isDelayed ? Frame.Delayed : Frame.Ready(state.Mark, state.Position, []), cancellationToken);
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Watch
    // ---------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Once a second: ends streams whose time is over, sends the signs of life, holds what was not checked in
    /// time, and returns who must be checked now.
    /// </summary>
    public IReadOnlyList<Receiver> Tick()
    {
        var due = new List<Receiver>();
        lock (_lock)
        {
            var now = time.GetTimestamp();
            ExpirePolls(now);
            _beat = (_beat + 1) % BeatEvery;
            foreach (var stream in _streams)
            {
                if (!stream.HasBegun) continue;
                else if (now >= stream.EndsAt) End(stream, Frame.EndOfTime);
                else if (stream.Beat == _beat) Send(stream, Frame.Alive);
                if (Expired(stream, now)) Hold(stream);
            }

            foreach (var receiver in _receivers.Values)
            {
                if (receiver.IsChecking || now < receiver.CheckAt) continue;
                receiver.IsChecking = true;
                receiver.CheckAt = now + Ticks(EveryOf(receiver));
                due.Add(receiver);
            }
        }

        return due;
    }

    /// <summary>What this receiver follows, once per topic. Seed the answers with grants that all tabs can retain.</summary>
    public IReadOnlyCollection<Question> QuestionsOf(Receiver receiver, Dictionary<Question, TopicAnswer>? answers = null)
    {
        lock (_lock)
        {
            answers ??= [];
            var now = time.GetTimestamp();
            foreach (var stream in receiver.Streams)
            {
                if (!stream.HasBegun) continue;
                if (answers.Count == 0) answers.EnsureCapacity(stream.Topics.Count);
                foreach (var topic in stream.Topics) PlanCheck(receiver, answers, topic, now);
            }

            return answers.Keys;
        }
    }

    private void PlanCheck(Receiver receiver, Dictionary<Question, TopicAnswer> answers, FollowedTopic topic, long now)
    {
        var question = topic.Question;
        var seen = answers.TryGetValue(question, out var previous);
        // Any tab that needs a fresh check wins. A shared check can only shorten an existing deadline.
        if (seen && previous.RecheckAt is null) return;
        if (topic.RecheckAt == 0 || topic.RecheckAt <= now || topic.HeldFrom is not null || Changed(receiver, topic))
            answers[question] = new TopicAnswer(ScopeAnswer.Unknown, null);
        else if (!seen)
            answers[question] = new TopicAnswer(ScopeAnswer.Allowed, topic.Addresses[0],
                topic.Addresses.Length > 1 ? topic.Addresses[1] : null, RecheckAt: topic.RecheckAt);
        else if (topic.RecheckAt < previous.RecheckAt)
            answers[question] = previous with { RecheckAt = topic.RecheckAt };
    }

    private bool Changed(Receiver receiver, FollowedTopic topic) =>
        facts?.Changes?.Changed(topic.Version, receiver.Site, receiver.Originator.ContactId, topic.Question.Scope!.Data.Table, topic.Question.Key) == true;

    private bool Expired(LiveStream stream, long now) => now >= stream.ScopeDeadline || time.GetElapsedTime(stream.CheckedAt, now) >= _grantLifetime;

    /// <summary>Uses the answers of a check that began at <paramref name="askedAt"/>.</summary>
    public void Apply(Receiver receiver, IReadOnlyDictionary<Question, TopicAnswer> answers, long askedAt)
    {
        lock (_lock)
        {
            receiver.IsChecking = false;
            var now = time.GetTimestamp();
            if (time.GetElapsedTime(askedAt, now) >= _grantLifetime)
            {
                foreach (var stream in receiver.Streams)
                    if (stream.HasBegun && stream.CheckedAt <= askedAt) Hold(stream);
                receiver.CheckAt = now;
                return;
            }

            // A timeout must not postpone another device's scheduled refresh.
            if (IsOpen(answers)) receiver.CheckAt = Math.Min(receiver.CheckAt, now + Ticks(CheckAgain));
            // A newer tab already has a more recent answer of its own.
            foreach (var stream in receiver.Streams.Where(stream => stream.HasBegun && !stream.HasEnded && stream.CheckedAt <= askedAt && now < stream.EndsAt))
            {
                // A tab may still have been opening when QuestionsOf took its snapshot. The shared answer
                // cannot extend the lifetime of a grant it did not check.
                if (stream.Topics.All(topic => answers.ContainsKey(topic.Question))) stream.CheckedAt = askedAt;
                Apply(stream, answers, isFirst: false);
            }

            PresenceChanged(receiver);
        }
    }

    /// <summary>The instance stops. Pages open their streams again elsewhere.</summary>
    public void EndAll()
    {
        lock (_lock)
        {
            _isStopping = true;
            foreach (var stream in Begun()) End(stream, Frame.EndForRestart);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Under the lock
    // ---------------------------------------------------------------------------------------------------------------------

    private TimeSpan EveryOf(Receiver receiver)
    {
        var every = Limits.RecheckEvery;
        if (every > CheckDetailedEvery && receiver.Streams.Any(stream => stream.PageId is not null)) return CheckDetailedEvery;
        if (every > CheckAnnouncedEvery && receiver.Streams.Any(stream => stream.AnnouncesPresence)) return CheckAnnouncedEvery;
        return every;
    }

    private void CheckReceiverLimits(Receiver receiver, IReadOnlyList<FollowedTopic> topics)
    {
        if (receiver.Streams.Count >= Limits.StreamsPerContact) throw Refuse(ErrorCode.Limited, "The caller has too many open streams.");
        // The first tab usually fits even before excluding the contact and repeated questions.
        if ((receiver.Streams.Count > 0 || topics.Count > Limits.TopicsPerContact)
            && receiver.Streams.SelectMany(stream => stream.Topics).Concat(topics).Select(topic => topic.Question)
                .Where(question => question != Question.AboutContact && question.Scope?.Shown is null).Distinct().Count() > Limits.TopicsPerContact)
            throw Refuse(ErrorCode.Limited, "The caller follows too many topics.");
    }

    private void ThrowIfFull(SiteRuntime site, IPAddress? visitor)
    {
        if (_streams.Count >= Limits.StreamsPerInstance) throw Refuse(ErrorCode.Unavailable, "The instance has too many open streams.");
        // A busy site must leave places for the others. No opening scans the other streams under the shared lock.
        var siteLimit = sites.Sites.Count > 1 ? Share(75) : Limits.StreamsPerInstance;
        if (_bySite.GetValueOrDefault(site).Streams >= siteLimit) throw Refuse(ErrorCode.Unavailable, "The site has too many open streams.");
        if (visitor is null) return;
        if (_byAddress.GetValueOrDefault(visitor) >= Limits.StreamsPerVisitorAddress) throw Refuse(ErrorCode.Limited, "The address of the visitor has too many open streams.");
        if (_visitors >= Share(settings.Limits.PublicCapacityPercent)) throw Refuse(ErrorCode.Unavailable, "Visitors have too many open streams.");

        int Share(int percent) => Math.Max(1, (int)((long)Limits.StreamsPerInstance * percent / 100));
    }

    private void Apply(LiveStream stream, IReadOnlyDictionary<Question, TopicAnswer> answers, bool isFirst)
    {
        if (answers.TryGetValue(Question.AboutContact, out var contact)) stream.AudienceRoles = contact.Roles;
        List<FollowedTopic>? allowed = null;
        var isHeldNow = false;
        foreach (var topic in stream.Topics)
        {
            // Without an answer the topic is younger than the question.
            if (!answers.TryGetValue(topic.Question, out var answer)) continue;
            answer = ScheduleCheck(stream, topic, topic.Grant(stream.Receiver.Site, answer, contact));
            switch (answer.Answer)
            {
                case ScopeAnswer.Allowed when topic.HeldFrom is not null:
                    topic.Addresses = answer.Addresses;
                    (allowed ??= []).Add(topic);
                    break;
                case ScopeAnswer.Allowed:
                    break;
                case ScopeAnswer.Unknown:
                    isHeldNow |= Hold(stream, topic);
                    break;
                default:
                    RefuseTopics(stream, answers, contact);
                    return;
            }
        }

        Resume(stream, allowed, isHeldNow, isFirst);
    }

    private TopicAnswer ScheduleCheck(LiveStream stream, FollowedTopic topic, TopicAnswer answer)
    {
        if (topic.Question.Scope?.RecheckEvery is not { } every) return answer;
        // A contact check must not renew this grant. A delayed retained answer cannot revive a held topic.
        if (!answer.RecheckAt.HasValue) topic.Version = answer.Version;
        var next = answer.RecheckAt ?? stream.CheckedAt + Ticks(every);
        var now = time.GetTimestamp();
        if (answer.Answer == ScopeAnswer.Allowed && (Changed(stream.Receiver, topic) || now >= next + Ticks(Grace)
            || answer.RecheckAt.HasValue && (topic.HeldFrom is not null || next <= now)))
        {
            answer = new TopicAnswer(ScopeAnswer.Unknown, null);
            stream.Receiver.CheckAt = now;
        }

        topic.RecheckAt = answer.Answer == ScopeAnswer.Allowed ? next : 0;
        if (topic.RecheckAt != 0) stream.Receiver.CheckAt = Math.Min(stream.Receiver.CheckAt, next);
        return answer;
    }

    private void RefuseTopics(LiveStream stream, IReadOnlyDictionary<Question, TopicAnswer> answers, TopicAnswer contact)
    {
        foreach (var other in stream.Topics)
            other.IsRefused = answers.TryGetValue(other.Question, out var last) && other.Grant(stream.Receiver.Site, last, contact).Answer is ScopeAnswer.Refused;
        // The page opens its stream again and learns which topic was refused.
        End(stream, Frame.EndOfPermission);
    }

    private void Resume(LiveStream stream, List<FollowedTopic>? allowed, bool isHeldNow, bool isFirst)
    {
        stream.ScopeDeadline = long.MaxValue;
        foreach (var topic in stream.Topics)
        {
            if (topic.RecheckAt != 0) stream.ScopeDeadline = Math.Min(stream.ScopeDeadline, topic.RecheckAt + Ticks(Grace));
        }

        if (allowed is null)
        {
            if (isHeldNow || isFirst) Send(stream, CatchUpOf(stream, [], _state!.Position));
            return;
        }

        var lists = ListsOf(allowed);
        var from = allowed.Min(topic => topic.HeldFrom!.Value);
        // Two checks can fail at different times and recover together. Replaying all topics from the oldest hold
        // would duplicate messages that were delivered before the later hold.
        EventPosition[] starts = allowed.Any(topic => topic.HeldFrom != from)
            ? [.. allowed.SelectMany(topic => topic.Addresses, (topic, _) => topic.HeldFrom!.Value)] : [];
        foreach (var topic in allowed) Follow(stream, topic);
        // A fresh page has no history to fetch. The queue still needs the safe position.
        string[] addresses = isFirst && from == _state!.Position ? [] : [.. allowed.SelectMany(topic => topic.Addresses)];
        Send(stream, CatchUpOf(stream, addresses, from, isFirst, starts, lists));
        // The details of the page went with its lease. It sends them again after each ready.
        if (!isFirst && allowed.Any(HasDetails)) Send(stream, Frame.Ready(_state!.Mark, _state.Position, []));
    }

    private void Hold(LiveStream stream)
    {
        var isHeldNow = false;
        foreach (var topic in stream.Topics) isHeldNow |= Hold(stream, topic);
        if (isHeldNow) Send(stream, CatchUpOf(stream, [], _state!.Position));
    }

    /// <summary>
    /// The topic gets no events for now, and its place among them is kept. Later the page gets everything after it, as when it opens a stream.
    /// </summary>
    private bool Hold(LiveStream stream, FollowedTopic topic)
    {
        if (topic.HeldFrom is not null) return false;
        Unfollow(stream, topic);
        topic.HeldFrom = _state!.Position;
        return true;
    }

    /// <summary>Addresses of shown jobs for which the page needs the list now. Each is handed out once.</summary>
    private static string[] ListsOf(IEnumerable<FollowedTopic> topics)
    {
        List<string>? lists = null;
        foreach (var topic in topics)
        {
            if (!topic.NeedsList) continue;
            topic.NeedsList = false;
            (lists ??= []).AddRange(topic.Addresses);
        }

        return lists is null ? [] : [.. lists];
    }

    private CatchUp CatchUpOf(LiveStream stream, string[] topics, EventPosition from, bool isFirst = false, EventPosition[]? starts = null, string[]? lists = null) => new()
    {
        Lists = lists ?? [],
        Mark = _state!.Mark,
        Topics = topics,
        Starts = starts ?? [],
        Roles = stream.AudienceRoles ?? [],
        From = from,
        To = _state.Position,
        Safe = stream.Topics.Min(topic => topic.HeldFrom),
        IsFirst = isFirst,
    };

    private void Follow(LiveStream stream, FollowedTopic topic)
    {
        topic.HeldFrom = null;
        foreach (var address in topic.Addresses)
        {
            if (!_topics.TryGetValue(address, out var followers)) _topics.Add(address, followers = new List<LiveStream>(1));
            followers.Add(stream);
        }
    }

    private void Unfollow(LiveStream stream, FollowedTopic topic)
    {
        if (topic.HeldFrom is not null) return;
        foreach (var address in topic.Addresses)
        {
            if (!_topics.TryGetValue(address, out var followers)) continue;
            followers.Remove(stream);
            if (followers.Count == 0) _topics.Remove(address);
        }
    }

    private static bool IsOpen(IReadOnlyDictionary<Question, TopicAnswer> answers) => answers.Values.Any(answer => answer.Answer is ScopeAnswer.Unknown);

    private LiveStream[] Begun() => [.. _streams.Where(stream => stream.HasBegun)];

    // ---------------------------------------------------------------------------------------------------------------------

    private async Task SendAsync(LiveStream[] receivers, StreamItem item, CancellationToken cancellationToken)
    {
        foreach (var stream in receivers)
        {
            Send(stream, item);
            if (++_delivered < Slice) continue;
            _delivered = 0;

            // Only the reader sends these slices. A late wake can replace one pause with a yield and shorten
            // the next pause by up to half. After a longer gap start afresh so idle time never pays for a burst.
            var now = time.GetTimestamp();
            var interval = Ticks(SlicePause);
            var due = (_sliceDue ?? now) + interval;
            if (now - due >= interval) due = now + interval;
            _sliceDue = Math.Max(now - interval / 2, due);
            var wait = time.GetElapsedTime(now, Math.Max(now, due));
            var minimum = TimeSpan.FromMilliseconds(1);
            if (!_yielded && wait < minimum)
            {
                _yielded = true;
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                _yielded = false;
                await Task.Delay(wait < minimum ? minimum : wait, time, cancellationToken);
            }
        }
    }

    private void Send(LiveStream stream, StreamItem item)
    {
        if (!stream.TryAdd(item)) AbortSlow(stream);
    }

    private void End(LiveStream stream, Frame reason)
    {
        // A graceful restart still drains authorized messages already in the queue.
        if (reason == Frame.EndOfPermission) stream.AudienceRoles = null;
        if (!stream.TryEnd(reason)) AbortSlow(stream);
    }

    private void AbortSlow(LiveStream stream)
    {
        if (!stream.TryAbort()) return;
        var receiver = stream.Receiver;
        var originator = OriginatorText.Of(receiver.Originator, receiver.VisitorKeyHash);
        EchoLog.SlowReader(logger, receiver.Site.Environment.Name, receiver.Site.Name, originator);
        LiveMetrics.SlowReaders.Add(1, LiveMetrics.TagsOf(stream.Receiver.Site));
    }

    private long Ticks(TimeSpan duration) => (long)(duration.TotalSeconds * time.TimestampFrequency);

    private static PortaqorException Refuse(ErrorCode code, string reason) => new(code, reason) { RetryAfter = TimeSpan.FromSeconds(5) };
}
