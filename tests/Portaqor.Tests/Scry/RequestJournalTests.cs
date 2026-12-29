using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Storage;
using Portaqor.TestKit;
using Portaqor.Threshold;
using Portaqor.Traverse;
using Portaqor.Vestige;

namespace Portaqor.Tests.Scry;

/// <summary>What the journal does in the process. The integration tests show what arrives in the database.</summary>
public sealed class RequestJournalTests : IDisposable
{
    private readonly FakeTimeProvider _time = new() { AutoAdvanceAmount = TimeSpan.Zero };
    private readonly JournalQueue _queue = new();
    private readonly Provider _logs = new();
    private readonly ILoggerFactory _loggers;
    private readonly RequestJournal _journal;
    private readonly CallFactory _factory;
    private readonly SiteRuntime _site;
    private readonly OperationDefinition _operation;

    public RequestJournalTests()
    {
        var model = TestModel.Create(p => p.Operation<None, None>("case.close").WithoutRecord("r").Allow(Rule.SignedIn()).Handle((_, _, _) => Task.FromResult(None.Value))).Require();
        (_site, _operation) = (model.Sites.Sites[0], model.Registrations.Operations["case.close"]);
        var redactor = new Redactor(model.Settings);
        _loggers = LoggerFactory.Create(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs).AddProvider(new LogCapture(_queue, _time)));
        _journal = new RequestJournal(_queue, redactor, _time, _loggers.CreateLogger<RequestJournal>(), model.Settings);
        _factory = new CallFactory(null!, null!, null!, null!, null!, new LogSwitches(_time, model.Settings), null!, _time, _loggers, redactor);
    }

    public void Dispose() => _loggers.Dispose();

    [Fact]
    public void Recording_success_does_not_grow_a_buffer_for_every_few_log_fields()
    {
        var settings = TestModel.Create().Require().Settings;
        var redactor = new Redactor(settings);
        using var factory = LoggerFactory.Create(logging => logging.AddProvider(new LogCapture(_queue, _time)));
        var logger = new RedactedLogger<RequestJournal>(factory, redactor);
        var journal = new RequestJournal(_queue, redactor, _time, logger, settings);
        var call = Create();
        using var scope = logger.BeginScope(call.LogScope);
        for (var i = 0; i < 100; i++) journal.Completed(call, 200, null, null);

        const int count = 2_000;
        var start = Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++) journal.Completed(call, 200, null, null);
        var bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / count;
        var elapsed = Stopwatch.GetElapsedTime(start);
        var result = $"{bytes:N0} bytes per completion, {elapsed.TotalMilliseconds:N1} ms for {count} calls";
        TestContext.Current.TestOutputHelper?.WriteLine(result);

        Assert.Contains("ended: succeeded 200", call.LogScope.Release().Last().Message, StringComparison.Ordinal);
        Assert.True(bytes < 2_000, result);
    }

    [Fact]
    public void A_failed_request_is_stored_with_everything_that_was_logged_during_it()
    {
        var call = Create();
        var (service, web) = (_loggers.CreateLogger("Customer.Service"), _loggers.CreateLogger("Microsoft.Extensions.Http"));
        using (call.BeginLogScope())
        {
            HandlerLog.Text(call.Logger, LogLevel.Information, "asked");
            HandlerLog.Text(web, LogLevel.Information, "GET https://x.example.com");
            HandlerLog.Text(service, LogLevel.Debug, "too small");
            HandlerLog.Text(service, LogLevel.Warning, "odd");
            _time.Advance(TimeSpan.FromMilliseconds(120));
            _journal.Completed(call, 500, "failed", new InvalidOperationException("Password=hunter22 broke"));
            HandlerLog.Text(service, LogLevel.Information, "afterwards");
        }

        var problem = Problem();
        Assert.Equal(
            ("main", "customers", "operation case.close", "contact", call.Originator.ContactId, "failed", (short)500, call.Reference, 120),
            (problem.Environment, problem.Site, problem.Operation, problem.OriginatorKind, problem.ContactId, problem.Code, problem.Status, problem.Reference, problem.DurationMs));
        // The text of a foreign exception needs detailed logging.
        Assert.Equal("InvalidOperationException", problem.Reason);
        var entries = Entries();
        Assert.Equal(["Portaqor.Handler", "Customer.Service", "Portaqor.Scry.RequestJournal", "Customer.Service"], entries.Select(entry => entry.Category));
        Assert.Equal("afterwards", entries[^1].Message);
        Assert.All(entries, entry => Assert.Equal(call.Reference, entry.Origin.Reference));
        Assert.Contains("Password=[removed]", entries[2].Exception!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_record_that_a_page_loses_is_told_once_a_minute()
    {
        var call = Create();
        var (first, second) = (new RowReference("smp_order", Guid.NewGuid()), new RowReference("smp_order", Guid.NewGuid()));
        for (var round = 0; round < 2; round++)
            foreach (var record in new[] { first, second }) _journal.StreamLost(call, ErrorCode.Denied, record, "The scope 'order' ended on an open page: No row with this ID fits the rules.");

        Assert.Equal([first, second], new[] { Problem(), Problem() }.Select(problem => problem.Record!.Value));
        Assert.False(_queue.Problems.TryRead(out _));
    }

    [Fact]
    public void What_waits_to_be_stored_does_not_keep_the_input_of_its_call()
    {
        // 10,000 entries can wait while PostgreSQL is away, and the input of each call can have megabytes.
        var input = Fail();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(input.IsAlive);
        Assert.NotEmpty(Entries());

        [MethodImpl(MethodImplOptions.NoInlining)]
        WeakReference Fail()
        {
            // Not the logger of the class: its test provider keeps what it got.
            using var loggers = LoggerFactory.Create(logging => logging.AddProvider(new LogCapture(_queue, _time)));
            var service = loggers.CreateLogger("Customer.Service");
            var call = Create();
            var body = new byte[1024];
            call.Input = body;
            using (call.BeginLogScope())
            {
                _journal.Completed(call, 500, "failed", new InvalidOperationException("broke"));
                HandlerLog.Text(service, LogLevel.Information, "afterwards");
            }

            return new WeakReference(body);
        }
    }

    [Fact]
    public void Of_a_successful_request_only_the_host_gets_the_log()
    {
        var call = Create();
        using (call.BeginLogScope())
        {
            HandlerLog.Text(call.Logger, LogLevel.Information, "worked");
            _journal.Completed(call, 200, null, null);
        }

        _journal.Completed(Create(), 499, null, null);

        Assert.False(_queue.Problems.TryPeek(out _));
        Assert.Empty(Entries());
        Assert.Equal(3, _logs.Entries.Count);
    }

    [Fact]
    public void Every_line_of_a_call_has_the_same_fields()
    {
        var call = Create();
        using (call.BeginLogScope())
        {
            _time.Advance(TimeSpan.FromMilliseconds(5));
            HandlerLog.Text(call.Logger, LogLevel.Information, "one");
            _journal.Completed(call, 200, null, null);
        }

        foreach (var entry in _logs.Entries)
        {
            Assert.Equal(call.Reference, entry.Scope["Reference"]);
            Assert.Equal("main", entry.Scope["Environment"]);
            Assert.Equal("customers", entry.Scope["Site"]);
            Assert.Equal($"contact:{call.Originator.ContactId:D}", entry.Scope["Originator"]);
            Assert.Equal("operation case.close", entry.Scope["Work"]);
            Assert.Equal(5L, entry.Scope["ElapsedMs"]);
            Assert.True(entry.Scope.ContainsKey("JobId"));
        }

        var end = _logs.Entries[^1].State;
        Assert.Equal((5L, "succeeded", 200), (end["DurationMs"], end["Outcome"], end["Status"]));
        Assert.Equal(["AuthorizationMs", "CodeMs", "DatabaseMs", "DataverseMs", "ServiceMs"], end.Keys.Where(key => key.EndsWith("Ms", StringComparison.Ordinal) && key != "DurationMs").Order());
    }

    [Fact]
    public void What_a_handler_logs_is_cleaned_before_any_provider_gets_it()
    {
        var call = Create();
        using (call.BeginLogScope())
            HandlerLog.Header(call.Logger, "Bearer abcdefghijkl", 3, new InvalidOperationException("Bearer abcdefghijkl"));

        var entry = Assert.Single(_logs.Entries);
        Assert.Equal("Got [removed] for 3\\nforged line", entry.Message);
        Assert.Equal(("[removed]", 3), (entry.State["Header"], entry.State["Count"]));
        Assert.StartsWith("System.InvalidOperationException: [removed]", entry.Exception!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefghijkl", entry.Exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_expected_refusal_needs_no_stack_and_an_unexpected_failure_does()
    {
        _journal.Completed(Create(), 403, "denied", new PortaqorException(ErrorCode.Denied, "No role fits."));
        _journal.Completed(Create(), 500, "failed", new InvalidOperationException("x"));

        Assert.Equal((LogLevel.Warning, false), (_logs.Entries[0].Level, _logs.Entries[0].Exception is not null));
        Assert.Contains("No role fits.", _logs.Entries[0].Message, StringComparison.Ordinal);
        Assert.Equal((LogLevel.Error, true), (_logs.Entries[1].Level, _logs.Entries[1].Exception is not null));
        Assert.Equal("No role fits.", Problem().Reason);
    }

    [Fact]
    public async Task The_span_and_the_metrics_show_where_the_time_went()
    {
        using var listener = new ActivityListener { ShouldListenTo = source => source.Name == "test", Sample = (ref _) => ActivitySamplingResult.AllData };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("test");
        using var measured = new Measurements("portaqor.call.duration", "portaqor.call.time");
        using var span = source.StartActivity("request")!;
        var call = Create("operation measured");
        await SpendAsync(CallPart.Authorization, 10);
        await SpendAsync(CallPart.Dataverse, 20);
        await SpendAsync(CallPart.Service, 30);
        await SpendAsync(CallPart.Database, 5);
        _time.Advance(TimeSpan.FromMilliseconds(35));

        _journal.Completed(call, 200, null, null);

        var parts = span.TagObjects.Where(tag => tag.Key.StartsWith("portaqor.time.", StringComparison.Ordinal)).ToDictionary(tag => tag.Key["portaqor.time.".Length..], tag => (double)tag.Value!);
        Assert.Equal(new() { ["authorization"] = 10, ["dataverse"] = 20, ["service"] = 30, ["database"] = 5, ["code"] = 35 }, parts);
        Assert.Equal(call.Timings.Elapsed.TotalMilliseconds, parts.Values.Sum());
        Assert.Equal((call.Reference, "succeeded"), (span.GetTagItem("portaqor.reference"), span.GetTagItem("portaqor.outcome")));
        var calls = measured.Of("portaqor.call.duration", "work", "operation measured");
        Assert.Equal(0.1, Assert.Single(calls).Value, 6);
        Assert.Equal(5, measured.Of("portaqor.call.time", "work", "operation measured").Count);

        async Task SpendAsync(CallPart part, int milliseconds)
        {
            using (call.Timings.Measure(part)) _time.Advance(TimeSpan.FromMilliseconds(milliseconds));
            await Task.Yield();
        }
    }

    [Theory]
    [InlineData("portaqor.call.duration")]
    [InlineData("portaqor.call.time")]
    public void A_listener_can_collect_either_call_measurement_on_its_own(string instrument)
    {
        using var measured = new Measurements(instrument);
        var call = Create("operation independent");
        _time.Advance(TimeSpan.FromMilliseconds(10));

        _journal.Completed(call, 200, null, null);

        Assert.Equal(0.01, Assert.Single(measured.Of(instrument, "work", call.Name)).Value, 6);
    }

    [Fact]
    public void A_span_keeps_each_timing_without_a_metrics_listener()
    {
        using var span = new Activity("trace only").Start();
        var call = Create();
        _time.Advance(TimeSpan.FromMilliseconds(10));

        _journal.Completed(call, 200, null, null);

        Assert.Equal(10d, span.GetTagItem("portaqor.time.code"));
        Assert.Equal(0d, span.GetTagItem("portaqor.time.database"));
    }

    [Fact]
    public void Telemetry_has_no_contact_and_no_name_from_outside()
    {
        using var listener = new ActivityListener { ShouldListenTo = source => source.Name == "test", Sample = (ref _) => ActivitySamplingResult.AllData };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("test");
        using var measured = new Measurements("portaqor.call.duration", "portaqor.call.time", "portaqor.call.refused");
        using var span = source.StartActivity("request")!;
        // A name that is not registered comes from the address of the request.
        var call = Create("operation invented-by-a-stranger", definition: false);

        _journal.Completed(call, 403, "denied", new PortaqorException(ErrorCode.Denied, "invented-by-a-stranger"));
        _journal.Refused(null, "0000-0000", RefusalReason.UnknownSite, "invented-by-a-stranger", null);

        var tags = measured.All.SelectMany(value => value.Tags).Concat(span.TagObjects).Select(tag => $"{tag.Value}").ToList();
        Assert.DoesNotContain(tags, tag => tag.Contains("stranger", StringComparison.Ordinal));
        Assert.DoesNotContain(tags, tag => tag.Contains(call.Originator.ContactId!.Value.ToString("D"), StringComparison.Ordinal));
        Assert.Contains("unknown", tags);
    }

    [Fact]
    public void A_page_that_calls_too_fast_is_stored_once_a_minute()
    {
        var contact = Guid.NewGuid();
        for (var i = 0; i < 100; i++) _journal.Completed(Create(contact: contact), 429, "limited", new PortaqorException(ErrorCode.Limited, "Too many."));
        Assert.Equal(1, _queue.Problems.Count);

        _journal.Completed(Create(), 429, "limited", new PortaqorException(ErrorCode.Limited, "Too many."));
        Assert.Equal(2, _queue.Problems.Count);

        _time.Advance(TimeSpan.FromSeconds(61));
        _journal.Completed(Create(contact: contact), 429, "limited", new PortaqorException(ErrorCode.Limited, "Too many."));
        Assert.Equal(3, _queue.Problems.Count);
        Assert.Equal(102, _logs.Entries.Count);
    }

    [Fact]
    public void A_full_queue_drops_the_oldest_and_counts_it()
    {
        using var measured = new Measurements("portaqor.journal.dropped");
        for (var i = 0; i < 5001; i++) _journal.Completed(Create($"operation {i}"), 403, "denied", null);

        Assert.Equal("operation 1", Problem().Operation);
        Assert.Equal(1, _queue.TakeDropped());
        Assert.Equal(0, _queue.TakeDropped());
        Assert.Contains(measured.All, value => value.Value == 1);
    }

    [Fact]
    public void The_log_of_one_call_cannot_grow_without_end()
    {
        var call = Create();
        using (call.BeginLogScope())
        {
            for (var i = 0; i < 1000; i++) HandlerLog.Number(call.Logger, i);
            _journal.Completed(call, 500, "failed", null);
        }

        var entries = Entries();
        Assert.Equal(50, entries.Count);
        Assert.Equal("entry 951", entries[0].Message);
    }

    [Fact]
    public void A_body_that_the_sender_did_not_deliver_is_no_fault_of_the_service()
    {
        var call = Create();
        call.IsBodyUnsent = true;

        _journal.Completed(call, 503, "unavailable", new PortaqorException(ErrorCode.Unavailable, "The body stood still."));

        var end = Assert.Single(_logs.Entries);
        Assert.Equal((LogLevel.Warning, false), (end.Level, end.Exception is not null));
    }

    [Fact]
    public void Privacy_controls_keep_counts_and_codes_without_details_or_networks()
    {
        var settings = TestModel.Create(changes: [("Portaqor:Diagnostics:OmitNetwork", "true"), ("Portaqor:Diagnostics:OmitReasons", "true")]).Require().Settings;
        var journal = new RequestJournal(_queue, new Redactor(settings), _time, _loggers.CreateLogger<RequestJournal>(), settings);
        journal.Completed(Create(), 500, "failed", new PortaqorException(ErrorCode.Failed, "private"));
        var failure = Problem();
        Assert.Equal("failed", failure.Code);
        Assert.Null(failure.Reason);
        journal.StreamLost(Create(), ErrorCode.Denied, null, "private");
        Assert.Null(Problem().Reason);
        journal.Refused(_site, "ABCD-EFGH", RefusalReason.Token, "private", IPAddress.Parse("192.0.2.77"));
        Assert.Equal("Token", Assert.Single(_queue.TakeRefusals()).Key.Reason);
        Assert.Equal("-", _logs.Entries[^1].State["Network"]);
        Assert.All(_logs.Entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.DoesNotContain("private", entry.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_refusal_is_counted_and_logged_with_its_reference_and_without_the_exact_address()
    {
        _journal.Refused(_site, "ABCD-EFGH", RefusalReason.Token, "Expired", IPAddress.Parse("192.0.2.77"));
        _journal.Refused(_site, "ABCD-EFGJ", RefusalReason.Token, "Expired", IPAddress.Parse("::ffff:192.0.2.78"));
        _journal.Refused(null, "ABCD-EFGK", RefusalReason.UnknownSite, null, IPAddress.Parse("2001:db8:1:2:3:4:5:6"));

        Assert.Equal([("main", "customers", "Token", 2L), ("-", "-", "UnknownSite", 1L)], _queue.TakeRefusals().Select(entry => (entry.Key.Environment, entry.Key.Site, entry.Key.Reason, entry.Calls)));
        Assert.Empty(_queue.TakeRefusals());
        Assert.False(_queue.Problems.TryPeek(out _));
        Assert.Equal(["192.0.2.0/24", "192.0.2.0/24", "2001:db8:1::/48"], _logs.Entries.Select(entry => entry.State["Network"]));
        Assert.Equal("ABCD-EFGH", _logs.Entries[0].State["Reference"]);
    }

    [Fact]
    public void A_line_says_nothing_of_what_a_call_does_not_have()
    {
        _journal.Completed(Create("job case.import", run: new Run()), null, "succeeded", null);
        _journal.Completed(Create(), 200, null, null);
        _journal.Refused(null, "ABCD-EFGK", RefusalReason.UnknownSite, null, null);

        foreach (var entry in _logs.Entries) Assert.DoesNotContain("(null)", entry.Message, StringComparison.Ordinal);
        Assert.Contains("ended: succeeded - after", _logs.Entries[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Attempts_of_jobs_are_logged_directly_and_never_stored_as_a_request()
    {
        var call = Create("job case.import", run: new Run());
        using (call.BeginLogScope())
        {
            HandlerLog.Text(call.Logger, LogLevel.Information, "step");
            Assert.Single(Entries());
            _journal.Completed(call, null, AuditOutcome.Failed, new PermanentJobException("The file is empty."));
        }

        Assert.False(_queue.Problems.TryPeek(out _));
        Assert.Single(Entries());
        var end = _logs.Entries[^1];
        Assert.Equal((LogLevel.Error, "The file is empty.", call.Lease!.Value.JobId), (end.Level, end.State["Reason"], end.Scope["JobId"]));
    }

    [Fact]
    public void A_broken_call_does_not_break_the_answer()
    {
        // About asks the input for its record, and this input is of the wrong type.
        var call = Create();
        call.Input = null;
        var broken = _factory.Create(call.Start with { Originator = null! });

        _journal.Completed(broken, 500, "failed", null);

        Assert.Contains("could not be recorded", _logs.Entries[^1].Message, StringComparison.Ordinal);
    }

    private RequestProblem Problem() => _queue.Problems.TryRead(out var problem) ? problem : throw new InvalidOperationException("Nothing was stored.");

    private List<LogEntry> Entries()
    {
        var entries = new List<LogEntry>();
        while (_queue.Entries.TryRead(out var entry)) entries.Add(entry);
        return entries;
    }

    private CallState Create(string name = "operation case.close", bool definition = true, Guid? contact = null, IJobRun? run = null) => _factory.Create(new CallStart
    {
        Kind = run is null ? CallKind.Operation : CallKind.Job,
        Name = name,
        Site = _site,
        Originator = new Originator(OriginatorKind.Contact, contact ?? Guid.NewGuid()),
        Reference = Calls.Reference.New(),
        Services = null!,
        Definition = definition ? _operation : null,
        Run = run,
    });

    /// <summary>A provider of the host.</summary>
    private sealed class Provider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public List<Entry> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("Microsoft", StringComparison.Ordinal) ? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance : new Logger(this);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public void Dispose() { }

        public sealed record Entry(LogLevel Level, string Message, Dictionary<string, object?> State, Dictionary<string, object?> Scope, Exception? Exception);

        private sealed class Logger(Provider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var scope = new Dictionary<string, object?>();
                provider._scopes.ForEachScope((values, into) =>
                {
                    if (values is IEnumerable<KeyValuePair<string, object?>> pairs) foreach (var (key, value) in pairs) into[key] = value;
                }, scope);
                provider.Entries.Add(new Entry(logLevel, formatter(state, exception), new((IEnumerable<KeyValuePair<string, object?>>)state!), scope, exception));
            }
        }
    }

    /// <summary>Everything that was measured while it exists. Other tests run at the same time, so ask by tag.</summary>
    private sealed class Measurements : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<Measured> _all = [];

        public Measurements(params string[] instruments)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == Telemetry.Meter && instruments.Contains(instrument.Name)) listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.Start();
        }

        public IReadOnlyList<Measured> All
        {
            get
            {
                lock (_all) return [.. _all];
            }
        }

        public IReadOnlyList<Measured> Of(string instrument, string tag, string value) =>
            [.. All.Where(measured => measured.Instrument == instrument && measured.Tags.Any(pair => pair.Key == tag && Equals(pair.Value, value)))];

        public void Dispose() => _listener.Dispose();

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            lock (_all) _all.Add(new Measured(instrument.Name, value, tags.ToArray()));
        }
    }

    private sealed record Measured(string Instrument, double Value, KeyValuePair<string, object?>[] Tags);

    private sealed class Run : IJobRun
    {
        public JobStop Stop => JobStop.None;

        public DateTimeOffset CreatedAt => DateTimeOffset.UnixEpoch;

        public JobLease Lease { get; } = new(Guid.CreateVersion7(), 1, Guid.NewGuid());

        public Task<TValue> StepAsync<TValue>(string name, Func<StepContext, CancellationToken, Task<TValue>> run, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TValue> StartOnceAsync<TValue>(
            string name, Func<StepContext, CancellationToken, Task<TValue>> start, Func<StepContext, CancellationToken, Task<(bool IsFound, TValue Value)>> confirm,
            Backoff every, TimeSpan confirmFor, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TValue> PollAsync<TValue>(
            string name, Func<CancellationToken, Task<(bool IsFound, TValue Value)>> probe, Backoff every, TimeSpan deadline, TValue none, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DisallowCancelAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReleaseFileAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Guid StepId(string name) => throw new NotSupportedException();

        public void BeginPart(string key) => throw new NotSupportedException();

        public Task ReportAsync(JobProgress progress, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<JobInput<TValue>> WaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class => throw new NotSupportedException();

        public Task<JobInput<TValue>?> TryWaitForAsync<TValue>(string input, TimeSpan deadline, string? key, CancellationToken cancellationToken) where TValue : class => throw new NotSupportedException();

        public Task DelayAsync(TimeSpan delay, string? key, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void PartlySucceeded(IReadOnlyCollection<ItemFailure> failures) => throw new NotSupportedException();
    }
}

/// <summary>What a consumer's handler logs.</summary>
internal static partial class HandlerLog
{
    [LoggerMessage(Message = "{Text}")]
    public static partial void Text(ILogger logger, LogLevel level, string text);

    [LoggerMessage(Level = LogLevel.Information, Message = "entry {Number}")]
    public static partial void Number(ILogger logger, int number);

    [LoggerMessage(Level = LogLevel.Error, Message = "Got {Header} for {Count}\nforged line")]
    public static partial void Header(ILogger logger, string header, int count, Exception exception);
}
