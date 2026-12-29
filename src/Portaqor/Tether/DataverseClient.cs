using System.Collections.Frozen;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Scry;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>As which application user a request is sent, and on whose account.</summary>
/// <param name="Environment">The environment.</param>
/// <param name="Purpose">Which of the two application users.</param>
/// <param name="Lane">The share of the parallel requests.</param>
/// <param name="Call">Null for questions of Portaqor itself.</param>
internal sealed record DataverseSender(EnvironmentRuntime Environment, DataversePurpose Purpose, DataverseLane Lane, CallState? Call)
{
    /// <summary>
    /// The longest pause that is waited for. A page gets its answer at once instead. A job waits, and with a longer pause it is given back
    /// without counting a failure.
    /// </summary>
    public TimeSpan Patience { get; init; } = Purpose is DataversePurpose.Jobs ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(5);

    /// <summary>How often a request is sent at most.</summary>
    public int Attempts => Purpose is DataversePurpose.Jobs ? 6 : 3;

    /// <summary>The user of a contact as whom the requests run, else they run as the application user itself.</summary>
    public MappedUser? ActsAs { get; init; }

    public static DataverseSender For(CallState call)
    {
        var purpose = PurposeOf(call.Kind);
        return new(call.Site.Environment, purpose, new(call.Site.Name, call.IsPublic, purpose is DataversePurpose.Jobs), call);
    }

    public static DataverseSender For(EnvironmentRuntime environment, DataversePurpose purpose) =>
        new(environment, purpose, InternalLane(purpose), null);

    /// <summary>For the questions about the user and the roles of a staff member.</summary>
    public static DataverseSender ForStaff(EnvironmentRuntime environment) =>
        new(environment, DataversePurpose.Pages, new DataverseLane(null, false, false, IsStaff: true), null);

    public static DataverseLane InternalLane(DataversePurpose purpose) => new(null, false, purpose is DataversePurpose.Jobs);

    public static DataversePurpose PurposeOf(CallKind kind) =>
        kind is CallKind.Job or CallKind.Event or CallKind.CatchUp or CallKind.Webhook or CallKind.Ended ? DataversePurpose.Jobs : DataversePurpose.Pages;
}

/// <summary>
/// Sends requests to the Web API: one pool of connections for each environment, the token, the budget of the application user, and repetitions where
/// they are safe. Everything that Portaqor asks of Dataverse goes through <see cref="SendAsync"/>. Singleton, safe for concurrent use.
/// </summary>
internal sealed partial class DataverseClient : IDisposable
{
    public const string ApiPath = "/api/data/v9.2/";

    /// <summary>
    /// Nobody joins a request of others that has run for longer, as long as a page waits. Dataverse may never answer it, and whoever joins it
    /// waits until <see cref="TimeLimit"/> ends it, also when Dataverse has long returned.
    /// </summary>
    public static readonly TimeSpan JoinedFor = TimeSpan.FromSeconds(30);

    /// <summary>For one answer. Dataverse itself gives up after two minutes.</summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(125);

    private static readonly Histogram<double> Duration = Telemetry.Meter.CreateHistogram("portaqor.dataverse.request.duration", "s", "Requests to Dataverse.", advice: Telemetry.Seconds);

    private static readonly Histogram<double> Waiting = Telemetry.Meter.CreateHistogram(
        "portaqor.dataverse.wait.duration", "s", "Time that a request waited for a free place or for the end of a pause.", advice: Telemetry.Seconds);

    private readonly DataverseTokens _tokens;
    private readonly IRedactor _redactor;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly FrozenDictionary<EnvironmentRuntime, Link> _links;

    public DataverseClient(DataverseTokens tokens, SiteRegistry sites, PortaqorSettings settings, IRedactor redactor, TimeProvider time, ILogger<DataverseClient> logger)
    {
        _tokens = tokens;
        _redactor = redactor;
        _time = time;
        _logger = logger;
        _links = sites.Environments.ToFrozenDictionary(environment => environment, environment => new Link(environment, time, settings.Limits.PublicDataversePercent));
    }

    /// <summary>The budget of an application user.</summary>
    public DataverseBudget Budget(EnvironmentRuntime environment, DataversePurpose purpose) => _links[environment].Budget(purpose);

    /// <summary>Both purposes use one application user, so they share its budget.</summary>
    public void ShareBudget(EnvironmentRuntime environment) => _links[environment].Share();

    /// <summary>
    /// How long ago Dataverse answered last, also with a refusal of one request. Null: never, or after that it was silent, refused the caller or
    /// failed. Negative while a pause runs that it asked for, because nobody asks it until then. Each application user has its own, when the two
    /// differ.
    /// </summary>
    public TimeSpan? LastAnswer(EnvironmentRuntime environment, DataversePurpose purpose) =>
        _links[environment].AnsweredAt(purpose) is not 0 and var at ? _time.GetElapsedTime(at) : null;

    /// <summary>Length of a full address, for the choice between GET and a batch.</summary>
    public static int LengthOf(EnvironmentRuntime environment, string address) => environment.Url.AbsoluteUri.TrimEnd('/').Length + ApiPath.Length + address.Length;

    /// <summary>The query of an address that Dataverse sent. Portaqor uses only this part, so the token goes to no other host.</summary>
    public static string QueryOf(string link) => link.IndexOf('?', StringComparison.Ordinal) is >= 0 and var start ? link[(start + 1)..]
        : throw new PortaqorException(ErrorCode.Failed, "Dataverse sent an address without a query.");

    private const string WhoAmI = "WhoAmI";

    /// <summary>The application user of a purpose, and the organization.</summary>
    public Task<(Guid UserId, Guid OrganizationId)> WhoAmIAsync(EnvironmentRuntime environment, DataversePurpose purpose, CancellationToken cancellationToken) =>
        WhoAmIAsync(DataverseSender.For(environment, purpose), cancellationToken);

    /// <summary>The same for a sender with a patience of its own.</summary>
    public async Task<(Guid UserId, Guid OrganizationId)> WhoAmIAsync(DataverseSender sender, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(sender, DataverseRequest.Get(WhoAmI, WhoAmI), cancellationToken);
        return answer.Json is { ValueKind: JsonValueKind.Object } json
            && json.TryGetProperty("UserId"u8, out var user) && user.TryGetGuid(out var userId)
            && json.TryGetProperty("OrganizationId"u8, out var organization) && organization.TryGetGuid(out var organizationId)
            ? (userId, organizationId)
            : throw new PortaqorException(ErrorCode.Failed, "Dataverse sent the answer of WhoAmI in another form than expected.");
    }

    /// <summary>
    /// Sends one request until it has a final answer. A refusal throws a <see cref="PortaqorException"/> with a <see cref="DataverseException"/>
    /// inside. The caller disposes the answer. A write is counted in the effects of the call.
    /// </summary>
    public async Task<DataverseAnswer> SendAsync(DataverseSender sender, DataverseRequest request, CancellationToken cancellationToken)
    {
        // Here, so that every request and every part of a batch carries the one caller of its sender.
        if (sender.ActsAs is { } user) request = request.ActingAs(user);
        if (request.Effect is not null) sender.Call?.BeginDataverseEffect(request.Effect);
        using var measured = sender.Call is { } call ? call.Timings.Measure(CallPart.Dataverse) : default;
        var isDetailed = LogRequest(sender, request);
        var link = _links[sender.Environment];
        var budget = link.Budget(sender.Purpose);
        var mayBeDone = false;
        var renewed = false;
        try
        {
            var attempt = 1;
            while (true)
            {
                DataverseProblem problem;
                var (token, place) = await EnterAsync(sender, budget, cancellationToken);
                using (place)
                {
                    var before = mayBeDone;
                    mayBeDone = true;
                    var (answer, failed) = await ExchangeAsync(link, budget, sender, request, token, attempt, cancellationToken);
                    if (failed is null)
                    {
                        LogTexts(sender, request, answer!, isDetailed);
                        return answer!;
                    }

                    answer?.Dispose();
                    problem = failed;
                    if (problem.NothingDone) mayBeDone = before;
                }

                if (isDetailed) LogTextOf(sender, request.Table, problem);

                if (problem.Status is HttpStatusCode.Unauthorized && !renewed)
                {
                    // The token was replaced or taken back before its end.
                    _tokens.Forget(sender.Environment, sender.Purpose, token);
                    renewed = true;
                    continue;
                }

                await RetryAsync(sender, request, problem, mayBeDone, attempt, cancellationToken);
                attempt++;
            }
        }
        catch (Exception exception) when (request.Effect is not null && !mayBeDone)
        {
            sender.Call?.Effects.Refused();
            sender.Call?.Effects.Failed(exception);
            throw;
        }
    }

    private async ValueTask RetryAsync(DataverseSender sender, DataverseRequest request, DataverseProblem problem, bool mayBeDone, int attempt, CancellationToken cancellationToken)
    {
        var wait = problem.RetryAfter ?? Delay(attempt, problem.Status);
        var again = problem.IsPassing && attempt < sender.Attempts && wait <= sender.Patience && (request.IsRepeatable || problem.NothingDone);
        if (!again) throw problem.ToException(request, mayBeDone);
        if (problem.RetryAfter is null) await Task.Delay(wait, _time, cancellationToken);
    }

    private bool LogRequest(DataverseSender sender, DataverseRequest request)
    {
        var isDetailed = sender.Call?.IsDetailed ?? _logger.IsEnabled(LogLevel.Debug);
        if (isDetailed && _logger.IsEnabled(LogLevel.Information) && request.Shape?.Invoke() is { Length: > 0 } shape) LogQuery(_logger, sender.Environment.Name, sender.Purpose, request.Table, shape);
        return isDetailed;
    }

    /// <summary>The parts of a batch that were refused inside an answer that is itself a success.</summary>
    private void LogTexts(DataverseSender sender, DataverseRequest batch, DataverseAnswer answer, bool isDetailed)
    {
        if (!isDetailed) return;
        for (var i = 0; i < answer.Parts.Count; i++)
            if (answer.Parts[i].Problem is { } problem) LogTextOf(sender, batch.Parts[i].Table, problem);
    }

    private void LogTextOf(DataverseSender sender, string table, DataverseProblem problem)
    {
        if (!_logger.IsEnabled(LogLevel.Information) || problem.Text is not { } text) return;
        var redacted = _redactor.Redact(text);
        LogText(_logger, sender.Environment.Name, sender.Purpose, table, problem.DiagnosticNumber, redacted);
    }

    public void Dispose()
    {
        foreach (var link in _links.Values) link.Dispose();
    }

    /// <summary>
    /// 0.25, 1, 4, 16 and 32 seconds, each with a random part, so that requests which failed together do not come back together. No wait is
    /// longer, so that work goes on within a minute after Dataverse has returned.
    /// </summary>
    private static TimeSpan Delay(int attempt, HttpStatusCode? status) =>
        TimeSpan.FromSeconds(Math.Clamp(0.25 * Math.Pow(4, attempt - 1), status is HttpStatusCode.TooManyRequests ? 1 : 0, 32) * (0.8 + (Random.Shared.NextDouble() * 0.4)));

    /// <summary>Token, place in the budget, and the gate of the call directly before the request.</summary>
    private async ValueTask<(string Token, DataverseBudget.Place Place)> EnterAsync(DataverseSender sender, DataverseBudget budget, CancellationToken cancellationToken)
    {
        while (true)
        {
            var token = await _tokens.GetAsync(sender.Environment, sender.Purpose, cancellationToken);
            var start = _time.GetTimestamp();
            var mayBeRefused = sender.Purpose is DataversePurpose.Pages && sender.Call is { Effects.HasReachedDataverse: false };
            var place = await budget.EnterAsync(sender.Lane, sender.Patience, cancellationToken, mayBeRefused);
            Waiting.Record(_time.GetElapsedTime(start).TotalSeconds, new("portaqor.environment", sender.Environment.Name), new("portaqor.purpose", sender.Purpose.ToString()));
            if (sender.Call is not { } call) return (token, place);
            call.Effects.HasReachedDataverse = true;
            var gate = call.Gate.PassAsync(cancellationToken);
            if (gate.IsCompletedSuccessfully) return (token, place);
            // A held call must not take a place away from others.
            place.Dispose();
            await gate;
        }
    }

    /// <summary>One request and its answer.</summary>
    private async Task<(DataverseAnswer? Answer, DataverseProblem? Problem)> ExchangeAsync(
        Link link, DataverseBudget budget, DataverseSender sender, DataverseRequest request, string token, int attempt, CancellationToken cancellationToken)
    {
        // Neither the address nor the query: they contain values.
        using var span = Telemetry.Source.StartActivity("dataverse", ActivityKind.Client);
        span?.SetTag("portaqor.environment", sender.Environment.Name).SetTag("portaqor.table", request.Table).SetTag("portaqor.purpose", sender.Purpose.ToString());
        var start = _time.GetTimestamp();
        using var limit = new CancellationTokenSource(TimeLimit, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        DataverseAnswer? answer = null;
        DataverseProblem? problem;
        try
        {
            using var message = request.ToMessage(link.Api, token);
            using var response = await link.Http.SendAsync(message, either.Token);
            if (Number(response.Headers, "x-ms-ratelimit-burst-remaining-xrm-requests") is { } remaining) budget.RemainingRequests = remaining;
            answer = await DataverseAnswer.ReadAsync(response, _time, either.Token);
            problem = answer.ProblemOf(request);
            // Both a larger recommendation and releasing this place can start queued requests. Apply the pause first.
            TimeSpan? pause = null;
            string? number = null;
            var narrow = false;
            var throttled = false;
            if (problem is not null) Observe(problem);
            else if (request.ContinuesOnError)
            {
                // A successful batch can contain a throttle. Leave the individual results to the caller and never replay the batch.
                foreach (var part in answer.Parts)
                    if ((part.Status is HttpStatusCode.TooManyRequests || part.RetryAfter is not null) && part.Problem is { } failed) Observe(failed);
            }

            if (pause is { } wait)
            {
                budget.PauseFor(wait, narrow);
                if (throttled) link.Paused(sender.Purpose, wait);
                LogPause(_logger, sender.Environment.Name, sender.Purpose, wait.TotalSeconds, number);
                if (problem is not null) problem = problem with { RetryAfter = wait };
            }

            if (Number(response.Headers, "x-ms-dop-hint") is > 0 and var parallel) budget.Recommend((int)Math.Min(parallel, int.MaxValue));

            // A batch asks for one pause, as long as its most restrictive part.
            void Observe(DataverseProblem failure)
            {
                if (failure.RetryAfter is null && failure.Status is not HttpStatusCode.TooManyRequests) return;
                narrow |= failure.ErrorNumber == "0x80072326";
                throttled |= failure.Status is HttpStatusCode.TooManyRequests;
                var delay = failure.RetryAfter ?? Delay(attempt, failure.Status);
                if (pause >= delay) return;
                pause = delay;
                number = failure.DiagnosticNumber;
            }
        }
        catch (HttpRequestException exception)
        {
            problem = DataverseProblem.NoAnswer(
                exception, neverSent: exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError);
        }
        catch (IOException exception)
        {
            problem = DataverseProblem.NoAnswer(exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A connection that was not made within its time comes as a cancellation that holds a TimeoutException. Nothing was sent then.
            problem = DataverseProblem.NoAnswer(exception, neverSent: exception.InnerException is TimeoutException);
        }

        // No answer, a refused token or user, and a failure of the server say nothing good about Dataverse, so the health check asks itself then.
        // One plug-in that fails or one missing privilege leaves its question answered. That question itself, WhoAmI, is answered only by success.
        // Who asks for a pause is there.
        var says = problem is null or { Status: HttpStatusCode.TooManyRequests }
            || (request.Table != WhoAmI && problem.Status is not (null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or >= HttpStatusCode.InternalServerError));
        link.Answered(sender.Purpose, says ? _time.GetTimestamp() : 0);
        if (problem is not null) span?.SetStatus(ActivityStatusCode.Error);
        Duration.Record(
            _time.GetElapsedTime(start).TotalSeconds,
            new("portaqor.environment", sender.Environment.Name),
            new("portaqor.purpose", sender.Purpose.ToString()),
            new("http.response.status_code", (int?)(problem is null ? answer!.Status : problem.Status) ?? 0));
        return (answer, problem);
    }

    private static long? Number(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>The connections and budgets of one environment.</summary>
    private sealed class Link(EnvironmentRuntime environment, TimeProvider time, int publicPercent) : IDisposable
    {
        private readonly DataverseBudget _pages = new(time, publicPercent);
        private readonly DataverseBudget _jobs = new(time, publicPercent);
        private volatile bool _isShared;
        private readonly long[] _answeredAt = new long[2];
        private readonly long[] _pausedUntil = new long[2];

        public Uri Api { get; } = new(environment.Url, ApiPath);

        /// <summary>
        /// No proxy and no redirect, so the token goes to this address only. No cookies: one of them would bind all requests to one server. No
        /// spans of the handler, because they have the address of the request.
        /// </summary>
        public HttpMessageInvoker Http { get; } = new(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ActivityHeadersPropagator = null,
        });

        /// <summary>
        /// When Dataverse answered last. While a pause after too many requests runs, its end: who asks for it is there, and nothing is sent before
        /// that, whatever happens to requests that were on their way.
        /// </summary>
        public long AnsweredAt(DataversePurpose purpose) =>
            Volatile.Read(ref _pausedUntil[UserOf(purpose)]) is var until && until > time.GetTimestamp() ? until : Volatile.Read(ref _answeredAt[UserOf(purpose)]);

        public void Answered(DataversePurpose purpose, long at) => Volatile.Write(ref _answeredAt[UserOf(purpose)], at);

        /// <summary>Of two pauses the later end counts.</summary>
        public void Paused(DataversePurpose purpose, TimeSpan pause)
        {
            ref var end = ref _pausedUntil[UserOf(purpose)];
            var until = time.GetTimestamp() + (long)(pause.TotalSeconds * time.TimestampFrequency);
            for (var known = Volatile.Read(ref end); until > known;)
            {
                var found = Interlocked.CompareExchange(ref end, until, known);
                if (found == known) return;
                known = found;
            }
        }

        public DataverseBudget Budget(DataversePurpose purpose) => UserOf(purpose) == (int)DataversePurpose.Pages ? _pages : _jobs;

        /// <summary>One application user for both purposes has one budget and one last answer.</summary>
        private int UserOf(DataversePurpose purpose) => (int)(_isShared ? DataversePurpose.Pages : purpose);

        public void Share()
        {
            _pages.IsShared = true;
            _isShared = true;
        }

        public void Dispose()
        {
            Http.Dispose();
            _pages.Dispose();
            _jobs.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dataverse {Environment} asked the application user for {Purpose} to wait {Seconds:0.#} seconds ({ErrorNumber}).")]
    private static partial void LogPause(ILogger logger, string environment, DataversePurpose purpose, double seconds, string? errorNumber);

    // Reads that no call asked for have no log scope, so the lines of the queries and refusals name the environment themselves.
    [LoggerMessage(Level = LogLevel.Information, Message = "Query for {Table} of the environment {Environment} ({Purpose}): {Query}")]
    private static partial void LogQuery(ILogger logger, string environment, DataversePurpose purpose, string table, string query);

    /// <summary>The detailed text may contain personal data. Only the host's logs may receive it.</summary>
    internal static bool IsErrorText(string category, EventId eventId) => eventId.Name == nameof(LogText) && category == typeof(DataverseClient).FullName;

    [LoggerMessage(EventName = nameof(LogText), Level = LogLevel.Information, Message = "Dataverse {Environment} refused a request for {Table} ({Purpose}, {ErrorNumber}): {Text}")]
    private static partial void LogText(ILogger logger, string environment, DataversePurpose purpose, string table, string? errorNumber, string text);
}
