using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Echo;
using Portaqor.Pipeline;
using Portaqor.Hosting;
using Portaqor.Scry;
using Portaqor.TestKit;
using Portaqor.Threshold;

namespace Portaqor.Tests.Echo;

/// <summary>One of them measures memory, so nothing else may run at the same time.</summary>
[CollectionDefinition(nameof(LiveStreamsTests), DisableParallelization = true)]
public sealed class LiveStreamsRunAlone;

/// <summary>The care for open streams, second by second and without HTTP.</summary>
[Collection(nameof(LiveStreamsTests))]
public sealed class LiveStreamsTests
{
    private const string Mark = "0a1b2c3d";
    private static readonly EventPosition Start = new(1000, 0);
    private readonly Clock _time = new();
    private readonly PortaqorModel _model;
    private readonly LiveStreams _streams;
    private readonly ScopeDefinition _scope;
    private readonly Guid _contact = Guid.CreateVersion7();
    private readonly List<LiveStream> _reading = [];

    public LiveStreamsTests()
    {
        _model = TestModel.Create(p => p.Scope("topic").WithoutRecord("Invented.").Allow(Rule.SignedIn()), TestModel.Named()).Require();
        _streams = new LiveStreams(_model.Settings, _model.Sites, new NoRedactor(), _time, NullLogger<LiveStreams>.Instance);
        _scope = _model.Registrations.Scopes["topic"];
    }

    [Fact]
    public async Task An_older_check_on_another_tab_cannot_restore_revoked_web_roles()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var call = Call(_contact);
        var first = _streams.Open(NewPage(false).Http, call, [new FollowedTopic(Question.AboutContact)], null);
        var older = new Dictionary<Question, TopicAnswer> { [Question.AboutContact] = new(ScopeAnswer.Allowed, "contact", Roles: ["Agent"]) };
        _streams.Begin(first, older, null, []);
        var askedAt = _time.GetTimestamp();
        _time.Advance(TimeSpan.FromSeconds(1));
        var recent = _streams.Open(NewPage(false).Http, call, [new FollowedTopic(Question.AboutContact)], null);
        _streams.Begin(recent, new Dictionary<Question, TopicAnswer> { [Question.AboutContact] = new(ScopeAnswer.Allowed, "contact", Roles: []) }, null, []);
        _streams.Apply(first.Receiver, older, askedAt);
        Assert.Empty(recent.AudienceRoles!);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_queued_audience_frame_is_checked_again_before_the_queue_drains(bool revoke, bool notice)
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var page = NewPage(isFrozen: false);
        var stream = _streams.Open(page.Http, Call(_contact), [new FollowedTopic(Question.AboutContact)], null, notices: notice);
        var opening = _streams.Begin(stream, Answers(["A"]), null, []);
        var message = new StoredEvent(new EventPosition(1001, 1), "main/customers/audience",
            notice ? EventKinds.Notice : EventKinds.Audience, notice ? EventKinds.Audience : "private", null,
            """{"roles":["A"],"contacts":[],"data":{"text":"hidden"}}"""u8.ToArray());
        await _streams.DeliverAsync([message], TestContext.Current.CancellationToken);
        if (revoke) _streams.Apply(stream.Receiver, Answers([]), _time.GetTimestamp());
        else _streams.EndAll();
        page.Begin(stream, opening);
        var text = await page.EndAsync(_streams);
        Assert.Equal(notice && !revoke, text.Contains("event: notice", StringComparison.Ordinal));
        if (revoke || notice) Assert.DoesNotContain("hidden", text, StringComparison.Ordinal);
        else Assert.Contains("hidden", text, StringComparison.Ordinal);

        static Dictionary<Question, TopicAnswer> Answers(string[] roles) => new()
        {
            [Question.AboutContact] = new TopicAnswer(ScopeAnswer.Allowed, "contact", Audience: "main/customers/audience", Roles: roles),
        };
    }

    [Fact]
    public async Task Audience_checks_before_each_write_do_not_allocate_per_receiver()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var stream = _streams.Open(NewPage(false).Http, Call(_contact), [new FollowedTopic(Question.AboutContact)], null);
        const string Address = "main/customers/audience";
        var answers = new Dictionary<Question, TopicAnswer>
        {
            [Question.AboutContact] = new(ScopeAnswer.Allowed, "contact", Audience: Address, Roles: ["Agent", "Staff"]),
        };
        _streams.Begin(stream, answers, null, []);
        var role = new AudienceRecipients(Address, ["Staff"], []);
        var other = new AudienceRecipients(Address, ["Other"], []);
        var wrongTopic = new AudienceRecipients("other", [], [_contact]);
        Assert.True(_streams.MayWrite(stream, role));
        Assert.False(_streams.MayWrite(stream, other));
        Assert.False(_streams.MayWrite(stream, wrongTopic));
        var before = GC.GetAllocatedBytesForCurrentThread();
        var allowed = 0;
        for (var i = 0; i < 10_000; i++)
        {
            if (_streams.MayWrite(stream, role)) allowed++;
            if (_streams.MayWrite(stream, other)) allowed++;
            if (_streams.MayWrite(stream, wrongTopic)) allowed++;
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"30,000 audience checks took {bytes} bytes");
        Assert.Equal(10_000, allowed);
        Assert.InRange(bytes, 0, 1024);
        _streams.Remove(stream);
    }

    [Fact]
    public async Task A_first_stream_counts_its_topics_once_and_ignores_the_contact_for_the_limit()
    {
        var settings = _model.Settings with { Live = _model.Settings.Live with { TopicsPerContact = 1 } };
        var streams = new LiveStreams(settings, _model.Sites, new NoRedactor(), _time, NullLogger<LiveStreams>.Instance);
        await streams.RestartAsync(Mark, Start, CancellationToken.None);
        var call = Call(_contact);
        var first = Question.AboutScope(_scope, new ScopeKey("a"));
        var second = Question.AboutScope(_scope, new ScopeKey("b"));

        LiveStream Follow(params Question[] questions) =>
            streams.Open(NewPage(false).Http, call, [.. questions.Select(question => new FollowedTopic(question))], null);

        Assert.Equal(ErrorCode.Limited, Assert.Throws<PortaqorException>(() => Follow(first, second)).Code);
        Assert.Equal(0, streams.Count);
        var one = Follow(Question.AboutContact, first);
        var two = Follow(first);
        Assert.Equal(ErrorCode.Limited, Assert.Throws<PortaqorException>(() => Follow(second)).Code);
        streams.Remove(one);
        streams.Remove(two);
        streams.Remove(Follow(second));
        Assert.Equal(0, streams.Count);
    }

    [Theory]
    [InlineData("main/customers/contact/11111111-1111-1111-1111-111111111111", "message", """{"type":"note","data":{"n":1}}""")]
    [InlineData("main/customers/broadcast", "message", """{"type":"note","data":{"n":1}}""")]
    [InlineData("main/*/scope/topic/key", "others", """{"type":"note","scope":"topic","key":"key","data":{"n":1}}""")]
    [InlineData("main/customers/scope/topic/key", "self", """{"type":"note","scope":"topic","key":"key","data":{"n":1}}""")]
    public void A_message_has_the_same_data_in_a_poll_and_in_a_stream_with_or_without_a_position(string topic, string kind, string expected)
    {
        var stored = new StoredEvent(Start, topic, kind, "note", null, """{"n":1}"""u8.ToArray());
        var frame = Frame.Of(stored, Mark, NullLogger.Instance, new NoRedactor());

        Assert.NotNull(frame);
        var body = $"event: message\ndata: {expected}\n\n";
        Assert.Equal(expected, Encoding.UTF8.GetString(frame.Data));
        Assert.Equal(body, Encoding.UTF8.GetString(frame.BytesWithoutId));
        Assert.Equal($"id: {Start.ToText(Mark)}\n{body}", Encoding.UTF8.GetString(frame.Bytes));
    }

    [Theory]
    [InlineData("self", true, false)]
    [InlineData("others", false, true)]
    [InlineData("audience", true, false)]
    [InlineData("notice", true, true)]
    public async Task A_notice_wakes_only_the_effective_audience(string route, bool sender, bool other)
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        const string Address = "main/customers/audience";
        var first = OpenFor(_contact, ["Agent"], notices: true);
        var second = OpenFor(Guid.CreateVersion7(), ["Admin"], notices: true);
        var ordinary = OpenFor(_contact, ["Agent"], notices: false);
        var payload = route == "audience" ? """{"roles":["Agent"],"contacts":[],"data":{}}"""u8.ToArray() : null;
        var notice = new StoredEvent(new EventPosition(1001, 1), Address, "notice", route, null, payload) { ContactId = _contact };
        await _streams.DeliverAsync([notice], TestContext.Current.CancellationToken);
        _streams.EndAll();
        Assert.Equal(sender, (await first.EndAsync(_streams)).Contains("event: notice", StringComparison.Ordinal));
        Assert.Equal(other, (await second.EndAsync(_streams)).Contains("event: notice", StringComparison.Ordinal));
        Assert.DoesNotContain("event: notice", await ordinary.EndAsync(_streams), StringComparison.Ordinal);

        Page OpenFor(Guid contact, string[] roles, bool notices)
        {
            var page = NewPage(isFrozen: false);
            var stream = _streams.Open(page.Http, Call(contact), [new FollowedTopic(Question.AboutContact)], null, notices);
            var answers = new Dictionary<Question, TopicAnswer>
            {
                [Question.AboutContact] = new TopicAnswer(ScopeAnswer.Allowed, $"contact/{contact:D}", Audience: Address, Roles: roles),
            };
            page.Begin(stream, _streams.Begin(stream, answers, null, []));
            return page;
        }
    }

    [Fact]
    public async Task An_empty_contact_cannot_restrict_a_message_by_sender()
    {
        var call = Call(Guid.Empty);
        var scopes = new CallScopes(call, _model.Registrations, null!, TimeSpan.Zero);
        var live = new Live(call, _model.Registrations, scopes, null!) { Presence = null! };
        var cancel = TestContext.Current.CancellationToken;
        var self = await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToSelfAsync("topic", new ScopeKey("a"), new object(), cancel));
        var others = await Assert.ThrowsAsync<InvalidOperationException>(() => live.SendToOthersAsync("topic", new ScopeKey("a"), new object(), cancel));
        Assert.Contains("Only a contact", self.Message, StringComparison.Ordinal);
        Assert.Contains("Only a contact", others.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("self")]
    [InlineData("others")]
    [InlineData("audience")]
    [InlineData("unknown")]
    [InlineData(null)]
    public void A_notice_with_incomplete_routing_is_ignored(string? route)
    {
        var stored = new StoredEvent(Start, "main/customers/audience", EventKinds.Notice, route, null, null);
        Assert.Null(Frame.Of(stored, Mark, NullLogger.Instance, new NoRedactor()));
    }

    [Fact]
    public void A_notice_never_exposes_message_or_recipient_details_even_if_present_in_storage()
    {
        var stored = new StoredEvent(Start, "main/customers/audience/topic/key", "notice", "notice", null, """{"data":"private"}"""u8.ToArray())
        {
            ContactId = _contact,
        };
        var frame = Frame.Of(stored, Mark, NullLogger.Instance, new NoRedactor());
        Assert.NotNull(frame);
        Assert.Equal("notice", frame.Name);
        Assert.Equal("{}", Encoding.UTF8.GetString(frame.Data));
        Assert.Equal("event: notice\ndata: {}\n\n", Encoding.UTF8.GetString(frame.BytesWithoutId));
        Assert.Null(frame.Recipients);
    }

    [Fact]
    public async Task A_fresh_stream_flushes_only_the_ready_frame_before_waiting()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var output = new Nowhere();
        var page = NewPage(isFrozen: false, output);
        var stream = _streams.Open(page.Http, Call(_contact), [new FollowedTopic(Question.AboutScope(_scope, new ScopeKey("a")))], null);
        page.Begin(stream, _streams.Begin(stream, Allowed(), null, []));

        Assert.Equal(1, output.Flushes);
        await page.EndAsync(_streams);
        Assert.Equal(2, output.Flushes);
    }

    [Fact]
    public async Task Every_stream_gets_a_sign_of_life_each_fifteen_seconds()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var pages = Enumerable.Range(0, 20).Select(_ => Open(contact: Guid.CreateVersion7())).ToList();

        Seconds(150);

        foreach (var page in pages) Assert.Equal(10, (await page.EndAsync(_streams)).Split(": alive\n\n").Length - 1);
    }

    [Theory]
    [InlineData(900, 200)]
    [InlineData(60, 60)]
    [InlineData(201, 200)]
    [InlineData(0, 1)]
    [InlineData(-30, 1)]
    public async Task A_stream_ends_after_200_seconds_or_with_its_token(int token, int expected)
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var page = Open(expiresAt: _time.GetUtcNow().AddSeconds(token));

        Seconds(expected - 1);
        Assert.False(page.Run.IsCompleted);
        Seconds(1);
        await page.Run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.EndsWith("event: end\ndata: {\"reason\":\"time\"}\n\n", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_answer_for_thirty_seconds_events_wait_and_the_position_stays()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var page = Open();
        await DeliverAsync(1);
        Seconds(29);
        await DeliverAsync(2);
        // The check has begun meanwhile, and its answer does not come.
        Seconds(1);
        await DeliverAsync(3);
        Assert.Equal(["ready", "1", "2"], await page.EventsAsync(3));

        _streams.Apply(page.Receiver, Allowed(), _time.GetTimestamp());
        await DeliverAsync(4);
        // The third event was held, so it is read from the database at the place before the fourth.
        Assert.Equal(["ready", "1", "2", "missed (1002, 1002)-(1003, 1003)", "4"], await page.EventsAsync(5));
    }

    [Fact]
    public async Task A_late_watch_cannot_extend_a_permission_or_skip_the_first_held_event()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var page = Open();
        _time.Advance(LiveStreams.MostAge);
        await DeliverAsync(1);
        _streams.Apply(page.Receiver, Allowed(), _time.GetTimestamp());
        await DeliverAsync(2);

        Assert.Equal(["ready", "missed (1000, 0)-(1001, 1001)", "2"], await page.EventsAsync(3));
    }

    [Fact]
    public async Task An_answer_that_arrives_after_its_own_deadline_cannot_release_held_events()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var page = Open();
        var askedAt = _time.GetTimestamp();
        Seconds(30);
        await DeliverAsync(1);
        _streams.Apply(page.Receiver, Allowed(), askedAt);
        await DeliverAsync(2);
        _streams.Apply(page.Receiver, Allowed(), _time.GetTimestamp());
        await DeliverAsync(3);

        Assert.Equal(["ready", "missed (1000, 0)-(1002, 1002)", "3"], await page.EventsAsync(3));
    }

    [Fact]
    public async Task A_token_that_expires_during_the_first_check_allows_neither_replay_nor_live_events()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var page = NewPage(isFrozen: false);
        var stream = _streams.Open(page.Http, Call(_contact), [new FollowedTopic(Question.AboutScope(_scope, new ScopeKey("a")))], _time.GetUtcNow().AddSeconds(1));
        await DeliverAsync(1);
        _time.Advance(TimeSpan.FromSeconds(2));
        page.Begin(stream, _streams.Begin(stream, Allowed(), Start.ToText(Mark), []));
        await DeliverAsync(2);
        _streams.Tick();

        Assert.Equal($"id: {Start.ToText(Mark)}\nevent: ready\ndata: {{\"refused\":[]}}\n\nevent: end\ndata: {{\"reason\":\"time\"}}\n\n", await page.EndAsync(_streams));
    }

    [Fact]
    public async Task Aborting_during_replay_stops_the_queue_before_the_next_live_event()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var page = NewPage(isFrozen: false);
        var stream = _streams.Open(page.Http, Call(_contact), [new FollowedTopic(Question.AboutScope(_scope, new ScopeKey("a")))], null);
        await DeliverAsync(1);
        var opening = _streams.Begin(stream, Allowed(), Start.ToText(Mark), []);
        await DeliverAsync(2);
        await stream.RunAsync(opening, (target, _) =>
        {
            target.TryAbort();
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.True(page.IsAborted);
        Assert.DoesNotContain("event: message", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Whoever_opens_a_stream_while_events_arrive_gets_each_one_once()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        await DeliverAsync(1);
        var late = Open(after: new EventPosition(1001, 1001).ToText(Mark));
        var behind = Open(after: Start.ToText(Mark));
        await DeliverAsync(2);

        Assert.Equal(["ready", "2"], await late.EventsAsync(2));
        Assert.Equal(["ready", "missed (1000, 0)-(1001, 1001)", "2"], await behind.EventsAsync(3));
    }

    [Fact]
    public async Task A_page_that_takes_longer_than_ten_seconds_for_a_write_is_cut_off()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var (frozen, healthy) = (Open(isFrozen: true), Open());

        Seconds(10);
        Assert.False(frozen.IsAborted);
        Seconds(1);

        Assert.True(frozen.IsAborted);
        Assert.False(healthy.IsAborted);
    }

    [Fact]
    public async Task A_page_is_not_slow_because_the_thread_that_writes_was_interrupted()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var writer = new Held();
        var page = NewPage(isFrozen: false, writer);
        var stream = _streams.Open(page.Http, Call(_contact), [new FollowedTopic(Question.AboutScope(_scope, new ScopeKey("a")))], null);
        page.Begin(stream, _streams.Begin(stream, Allowed(), null, []));
        writer.Holds = _time.Interrupts = true;

        await DeliverAsync(1);
        Assert.True(SpinWait.SpinUntil(() => _time.IsInterrupted || writer.IsHeld, TimeSpan.FromSeconds(5)));
        _time.Advance(TimeSpan.FromMinutes(1));
        _time.Interrupts = false;
        Assert.True(SpinWait.SpinUntil(() => writer.IsHeld, TimeSpan.FromSeconds(5)));
        // The time of the write counts from here, whatever the clock said when it began.
        Assert.True(SpinWait.SpinUntil(() => _time.Timers > 0, TimeSpan.FromSeconds(5)));
        Seconds(1);

        Assert.False(page.IsAborted);
        Seconds(10);
        Assert.True(page.IsAborted);
    }

    [Fact]
    public async Task A_late_timer_shortens_the_next_pause_by_at_most_one_slice()
    {
        await FollowWithOneSliceAsync();

        await SliceAsync(1, pause: 5, elapsed: 7);
        await SliceAsync(2, pause: 3, elapsed: 3);
        await SliceAsync(3, pause: 5, elapsed: 10);
        await SliceAsync(4, pause: 0, elapsed: 0);
        await SliceAsync(5, pause: 5, elapsed: 5);

        _time.Advance(TimeSpan.FromSeconds(1));
        await SliceAsync(6, pause: 5, elapsed: 5);
    }

    [Theory]
    [InlineData(12, 0, 3)] // Two milliseconds of a late wake still count after yielding.
    [InlineData(14, 0.5, 2)] // At most half the interval counts toward the next pause.
    [InlineData(14, 2, 1)] // Even when the work took most of the time left, never yield twice without a timer.
    public async Task After_one_yield_the_reader_sets_a_timer_with_at_most_half_a_slice_carried_over(int wake, double work, int pause)
    {
        await FollowWithOneSliceAsync();
        await SliceAsync(1, pause: 5, elapsed: wake);
        await SliceAsync(2, pause: 0, elapsed: 0);
        _time.Advance(TimeSpan.FromMilliseconds(work));
        await SliceAsync(3, pause, elapsed: pause);
    }

    private async Task SliceAsync(int number, int pause, int elapsed)
    {
        var timers = _time.Timers;
        var delivery = _streams.DeliverAsync([Message(number)], CancellationToken.None);
        Assert.Equal(timers + (pause == 0 ? 0 : 1), _time.Timers);
        if (pause > 0) Assert.Equal(TimeSpan.FromMilliseconds(pause), _time.LastTimer);
        _time.Advance(TimeSpan.FromMilliseconds(elapsed));
        await delivery;
    }

    [Fact]
    public async Task The_reader_can_stop_even_when_the_next_slice_is_already_due()
    {
        await FollowWithOneSliceAsync();
        var delivery = _streams.DeliverAsync([Message(1)], CancellationToken.None);
        _time.Advance(TimeSpan.FromMilliseconds(10));
        await delivery;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _streams.DeliverAsync([Message(2)], new CancellationToken(canceled: true)));
    }

    private async Task FollowWithOneSliceAsync()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        // Hold the pages before their first write so that only the reader sets timers.
        for (var i = 0; i < 100; i++)
        {
            var stream = _streams.Open(NewPage(false).Http, Call(Guid.CreateVersion7()), [new FollowedTopic(Question.AboutScope(_scope, new ScopeKey("a")))], null);
            _streams.Begin(stream, Allowed(), null, []);
        }
    }

    [Fact]
    public async Task A_page_with_256_waiting_events_is_cut_off_at_the_next_one()
    {
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var (frozen, healthy) = (Open(isFrozen: true), Open());

        // One entry of the queue is the beginning of the stream.
        for (var number = 1; number < LiveStream.MostWaiting; number++) await DeliverAsync(number);
        Assert.False(frozen.IsAborted);
        Assert.Equal(LiveStream.MostWaiting, (await healthy.EventsAsync(LiveStream.MostWaiting)).Length);
        await DeliverAsync(LiveStream.MostWaiting);

        Assert.True(frozen.IsAborted);
        Assert.False(healthy.IsAborted);
        Assert.Equal(LiveStream.MostWaiting + 1, (await healthy.EventsAsync(LiveStream.MostWaiting + 1)).Length);
    }

    /// <summary>What the tests before have left goes over several collections, for example buffers of a shared pool. It would count as negative here.</summary>
    private static async Task<long> SettledMemoryAsync()
    {
        var (last, now) = (long.MaxValue, GC.GetTotalMemory(forceFullCollection: true));
        for (var round = 0; round < 50 && last - now > 10_000; round++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
            GC.WaitForPendingFinalizers();
            (last, now) = (now, GC.GetTotalMemory(forceFullCollection: true));
        }

        return now;
    }

    /// <summary>Only what this module keeps. The integration tests measure it together with Kestrel.</summary>
    [Fact]
    public async Task An_idle_stream_keeps_less_than_four_kilobytes()
    {
        const int Count = 1000;
        await _streams.RestartAsync(Mark, Start, CancellationToken.None);
        var pages = Enumerable.Range(0, Count).Select(_ => new Page(isFrozen: false, new Nowhere())).ToList();
        var calls = Enumerable.Range(0, Count).Select(_ => Call(Guid.CreateVersion7())).ToList();
        var before = await SettledMemoryAsync();

        foreach (var (index, page) in pages.Index())
        {
            var stream = _streams.Open(page.Http, calls[index], [new FollowedTopic(Question.AboutContact), new FollowedTopic(Question.AboutScope(_scope, new ScopeKey("a")))], null);
            var answers = Allowed();
            answers.Add(Question.AboutContact, new TopicAnswer(ScopeAnswer.Allowed, $"main/customers/contact/{index}"));
            page.Begin(stream, _streams.Begin(stream, answers, null, []));
        }

        var each = (GC.GetTotalMemory(forceFullCollection: true) - before) / Count;
        TestContext.Current.TestOutputHelper?.WriteLine($"Bytes for each stream: {each:N0}.");
        Assert.InRange(each, 100, 4096);
        Assert.Equal(Count, _streams.Count);
        GC.KeepAlive(pages);
        GC.KeepAlive(calls);
    }

    [Fact]
    public void The_network_of_a_visitor_with_IPv6_counts_as_one_address()
    {
        Assert.Equal(Address("2001:db8:1:2::1"), Address("2001:db8:1:2:ffff:ffff:ffff:ffff"));
        Assert.NotEqual(Address("2001:db8:1:2::1"), Address("2001:db8:1:3::1"));
        Assert.Equal(Address("192.0.2.1"), Address("::ffff:192.0.2.1"));
        Assert.NotEqual(Address("192.0.2.1"), Address("192.0.2.2"));
        Assert.Equal(Address(null), Address(null));

        IPAddress Address(string? text) => VisitorAddress.Of(Call(_contact, text is null ? null : IPAddress.Parse(text)));
    }

    /// <summary>What the watch does each second. A check that is due begins and gets no answer.</summary>
    private void Seconds(int count)
    {
        for (; count > 0; count--)
        {
            // A page that reads may be in the middle of a write on another thread. The clock of the test must not run away from it, or it counts as slow.
            foreach (var stream in _reading) Assert.True(SpinWait.SpinUntil(() => !stream.IsWriting, TimeSpan.FromSeconds(5)));
            _time.Advance(TimeSpan.FromSeconds(1));
            _streams.Tick();
        }
    }

    private static StoredEvent Message(int number) => new(
        new EventPosition(1000 + (ulong)number, 1000 + number), "main/customers/scope/topic/a", EventKinds.Message, "m", null, Encoding.UTF8.GetBytes($"{number}"));

    private async Task DeliverAsync(int number)
    {
        var delivering = _streams.DeliverAsync([Message(number)], CancellationToken.None);
        // Now and then the delivery pauses.
        while (!delivering.IsCompleted) _time.Advance(TimeSpan.FromMilliseconds(5));
        await delivering;
    }

    private Dictionary<Question, TopicAnswer> Allowed() =>
        new() { [Question.AboutScope(_scope, new ScopeKey("a"))] = new TopicAnswer(ScopeAnswer.Allowed, "main/customers/scope/topic/a") };

    private Page Open(string? after = null, bool isFrozen = false, Guid? contact = null, DateTimeOffset? expiresAt = null)
    {
        var page = NewPage(isFrozen);
        var stream = _streams.Open(page.Http, Call(contact ?? _contact), [new FollowedTopic(Question.AboutScope(_scope, new ScopeKey("a")))], expiresAt);
        page.Begin(stream, _streams.Begin(stream, Allowed(), after, []));
        if (!isFrozen) _reading.Add(stream);
        return page;
    }

    /// <summary>A page behind the answer body that every request has, which is what breaks off a write that waits too long.</summary>
    private Page NewPage(bool isFrozen, PipeWriter? writer = null)
    {
        var page = new Page(isFrozen, writer);
        page.Http.Features.Set<IHttpResponseBodyFeature>(new AnswerBody(page.Http, page, new AnswerRoom(), _model.Settings, _time, NullLogger.Instance));
        return page;
    }

    private CallState Call(Guid contact, IPAddress? address = null) => new CallFactory(null!, null!, null!, null!, null!, null!, null!, _time, NullLoggerFactory.Instance).Create(new CallStart
    {
        Kind = CallKind.Stream, Name = "events", Site = _model.Sites.Find("customers")!, Originator = new Originator(OriginatorKind.Contact, contact), Reference = "TEST-TEST",
        Services = null!, ClientAddress = address,
    });

    private sealed class Clock : FakeTimeProvider
    {
        private readonly Thread _test = Thread.CurrentThread;
        private volatile bool _interrupts;
        private volatile bool _isInterrupted;

        /// <summary>While it is set, every other thread stops between reading the time and using it.</summary>
        public bool Interrupts { get => _interrupts; set => _interrupts = value; }

        public bool IsInterrupted => _isInterrupted;

        /// <summary>How many timers there have been.</summary>
        public int Timers => _timers;

        public TimeSpan LastTimer { get; private set; }

        private volatile int _timers;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            LastTimer = dueTime;
            _timers++;
            return timer;
        }

        public override long GetTimestamp()
        {
            var now = base.GetTimestamp();
            if (!_interrupts || Thread.CurrentThread == _test) return now;
            _isInterrupted = true;
            SpinWait.SpinUntil(() => !_interrupts, TimeSpan.FromSeconds(5));
            return now;
        }
    }

    /// <summary>A page that reads until it holds, and then never again.</summary>
    private sealed class Held : PipeWriter
    {
        private readonly TaskCompletionSource<FlushResult> _never = new();
        private volatile bool _holds;
        private volatile bool _isHeld;

        public bool Holds { get => _holds; set => _holds = value; }

        public bool IsHeld => _isHeld;

        public override void Advance(int bytes) { }

        public override void CancelPendingFlush() { }

        public override void Complete(Exception? exception = null) { }

        public override Memory<byte> GetMemory(int sizeHint = 0) => new byte[Math.Max(sizeHint, 4096)];

        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            if (!_holds) return new(new FlushResult(false, false));
            _isHeld = true;
            return new(_never.Task);
        }
    }

    private sealed class Page : IHttpResponseBodyFeature, IHttpRequestLifetimeFeature
    {
        private readonly Pipe _pipe;
        private readonly PipeWriter? _writer;
        private readonly StringBuilder _text = new();

        public Page(bool isFrozen, PipeWriter? writer = null)
        {
            _writer = writer;
            _pipe = new Pipe(new PipeOptions(pauseWriterThreshold: isFrozen ? 1 : 0, resumeWriterThreshold: 0, useSynchronizationContext: false));
            Http.Features.Set<IHttpResponseBodyFeature>(this);
            Http.Features.Set<IHttpRequestLifetimeFeature>(this);
        }

        public DefaultHttpContext Http { get; } = new();

        public Task Run { get; private set; } = null!;

        public Receiver Receiver { get; private set; } = null!;

        public bool IsAborted { get; private set; }

        public string Text
        {
            get
            {
                while (_pipe.Reader.TryRead(out var read) && !read.Buffer.IsEmpty)
                {
                    _text.Append(Encoding.UTF8.GetString(read.Buffer));
                    _pipe.Reader.AdvanceTo(read.Buffer.End);
                }

                return _text.ToString();
            }
        }

        public Stream Stream => throw new NotSupportedException();

        public PipeWriter Writer => _writer ?? _pipe.Writer;

        public CancellationToken RequestAborted { get; set; }

        public void Begin(LiveStream stream, IReadOnlyList<Frame> opening)
        {
            Receiver = stream.Receiver;
            Run = stream.RunAsync(opening, (target, missed) =>
            {
                if (missed.Topics.Length > 0 && missed.From != missed.To)
                {
                    var body = Encoding.UTF8.GetBytes($"\"missed {Short(missed.From)}-{Short(missed.To)}\"");
                    var stored = new StoredEvent(missed.To, missed.Topics[0], EventKinds.Message, "test", null, body);
                    target.Write(Frame.Of(stored, missed.Mark, NullLogger.Instance, new NoRedactor())!);
                }

                return Task.CompletedTask;
            }, CancellationToken.None);

            static string Short(EventPosition position) => $"({position.Transaction}, {position.Number})";
        }

        /// <summary>The numbers of the messages, once there are so many events.</summary>
        public async Task<string[]> EventsAsync(int count)
        {
            string[] events = [];
            for (var wait = 0; wait < 500; wait++)
            {
                events = [.. Text.Split("\n\n").Where(part => part.Contains("event: ", StringComparison.Ordinal)).Select(part =>
                    part.Contains("event: ready", StringComparison.Ordinal) ? "ready" : part.Split("\"data\":")[1].TrimEnd('}').Trim('"'))];
                if (events.Length >= count) break;
                await Task.Delay(2);
            }

            return events;
        }

        /// <summary>Ends the stream and returns everything that it got.</summary>
        public async Task<string> EndAsync(LiveStreams streams)
        {
            streams.EndAll();
            await Run.WaitAsync(TimeSpan.FromSeconds(5));
            return Text;
        }

        public void Abort() => IsAborted = true;

        public void DisableBuffering() { }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task CompleteAsync() => Task.CompletedTask;
    }

    /// <summary>Forgets what is written.</summary>
    private sealed class Nowhere : PipeWriter
    {
        private static readonly byte[] Buffer = new byte[4096];

        public override void Advance(int bytes) { }

        public override Memory<byte> GetMemory(int sizeHint = 0) => Buffer;

        public override Span<byte> GetSpan(int sizeHint = 0) => Buffer;

        public int Flushes { get; private set; }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            Flushes++;
            return default;
        }

        public override void CancelPendingFlush() { }

        public override void Complete(Exception? exception = null) { }
    }

    private sealed class NoRedactor : IRedactor
    {
        public string Redact(string text) => text;

        public string Describe(Exception exception) => exception.ToString();
    }
}
