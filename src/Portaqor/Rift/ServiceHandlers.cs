using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Polly.CircuitBreaker;
using Portaqor.Calls;
using Portaqor.Scry;

namespace Portaqor.Rift;

/// <summary>
/// The outermost handler of a service client, made for one call. It keeps the request at the registered address, decides whether it may be repeated,
/// and says <see cref="ErrorCode.Unavailable"/> for a service that cannot answer.
/// </summary>
internal sealed partial class ServiceHandler(ServiceChannel channel, CallState call, IRedactor redactor, TimeProvider time, ILogger logger, HttpMessageHandler inner, ServiceConnection connection) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await SendCheckedAsync(request, cancellationToken);
        }
        catch (Exception exception)
        {
            // The effect of the request has ended before, so a watch knows whether it may have arrived.
            call.Effects.Failed(exception);
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendCheckedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        channel.Target.Check(request);
        var effect = new ServiceEffect(call, request, channel.Target);
        var previous = connection.Current.Value;
        connection.Current.Value = effect;
        var began = time.GetTimestamp();
        // Null: nobody waited for the answer, or a rule of the host stopped the request. That says nothing about the service.
        bool? failed = null;
        HttpStatusCode? status = null;
        try
        {
            var pipeline = effect.CanRepeat ? channel.Repeated : channel.Once;
            var response = await pipeline.ExecuteAsync(static async (state, token) => await state.Handler.PassOnAsync(state.Request, token), (Handler: this, Request: request), cancellationToken);
            status = response.StatusCode;
            // The status codes with which a service or the proxy before it says that it cannot answer now.
            // 401 says that the credential of the host is not valid any more.
            failed = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;
            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)) return response;
            using (response) throw channel.Unavailable($"answered {(int)response.StatusCode}.", retryAfter: channel.RetryAfter(response));
        }
        catch (BrokenCircuitException exception)
        {
            failed = true;
            throw channel.Unavailable("has failed too often and gets no calls for a short time.", exception, exception.RetryAfter);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException)
        {
            failed = true;
            // The handler of the consumer may catch the exception, so the reason is written here.
            var reason = redactor.Redact((exception.InnerException as AddressRefusedException ?? exception).Message);
            LogFailed(logger, channel.Name, reason);
            throw channel.Unavailable($"cannot be reached: {reason}", exception);
        }
        finally
        {
            connection.Current.Value = previous;
            effect.End();
            if (effect.HasNoCredential) failed = true;
            if (failed is { } outcome) channel.Health.Record(began, outcome);
            if (channel.Settings.LogCalls)
            {
                var milliseconds = (long)time.GetElapsedTime(began).TotalMilliseconds;
                if ((status ?? effect.Answer) is { } known) LogAnswered(logger, channel.Name, request.Method.Method, (int)known, milliseconds);
                else if (effect.WasTried) LogUnanswered(logger, channel.Name, request.Method.Method, milliseconds);
            }
        }
    }

    /// <summary>A body that comes from a stream is gone after the first time.</summary>
    internal static bool HasLastingBody(HttpRequestMessage request) => request.Content is null or ByteArrayContent or ReadOnlyMemoryContent or System.Net.Http.Json.JsonContent;

    private Task<HttpResponseMessage> PassOnAsync(HttpRequestMessage request, CancellationToken cancellationToken) => base.SendAsync(request, cancellationToken);

    // One line for each call, with its repetitions. Without the address: its path and query can hold IDs, names and keys.
    [LoggerMessage(Level = LogLevel.Information, Message = "The service {Service} answered {Method} with {Status} after {Milliseconds} ms.")]
    private static partial void LogAnswered(ILogger logger, string service, string method, int status, long milliseconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "The service {Service} gave no answer to {Method} within {Milliseconds} ms.")]
    private static partial void LogUnanswered(ILogger logger, string service, string method, long milliseconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The service {Service} cannot be reached: {Reason}")]
    private static partial void LogFailed(ILogger logger, string service, string reason);
}

/// <summary>Whether a request may have changed something at the service. Reported once, however often it is sent.</summary>
internal sealed class ServiceEffect
{
    private readonly CallEffects? _effects;
    private readonly HttpMethod _method;
    private readonly ServiceTarget? _readTarget;
    private readonly string? _question;
    private readonly string? _retryKey;
    private string? _retryPath;
    private bool _hasBegun;
    private bool _mayHaveArrived;

    public ServiceEffect(CallState call, HttpRequestMessage request, ServiceTarget target)
    {
        _method = request.Method;
        var changes = target.Changes(request);
        if (!changes && target.Asks(request)) _question = request.RequestUri!.PathAndQuery;
        var reads = !changes && (_method == HttpMethod.Get || _method == HttpMethod.Head || _question is not null);
        // A rule can ask a question by POST, for example of a CAPTCHA provider.
        if (reads) _readTarget = target;
        else if (!call.IsCheck) _effects = call.Effects;
        if (!reads) _retryKey = RetryKey(request);
        CanRepeat = ServiceHandler.HasLastingBody(request) && (reads || _retryKey is not null);
    }

    public bool CanRepeat { get; }

    /// <summary>The service could not be asked, because the host has no usable key or got no token for it.</summary>
    public bool HasNoCredential { get; private set; }

    public void MissCredential() => HasNoCredential = true;

    /// <summary>At least one attempt left this service, or tried to connect.</summary>
    public bool WasTried { get; private set; }

    /// <summary>A size limit can reject the body after the service has answered.</summary>
    public HttpStatusCode? Answer { get; set; }

    // A sign-in handler runs after the choice of retry policy, before each attempt.
    public void Check(HttpRequestMessage request)
    {
        if (request.Method != _method) throw new InvalidOperationException("The sign-in handler changed the HTTP method.");
        if (_readTarget?.Changes(request) is true) throw new InvalidOperationException("The sign-in handler turned a read into a change.");
        // A signature may add a query to a plain path. A question registered with a query must keep it.
        if (_question is not null && request.RequestUri!.PathAndQuery != _question && request.RequestUri.AbsolutePath != _question)
            throw new InvalidOperationException("The sign-in handler changed the path or registered query of a question.");
        // A worker can rerun a step even when this client can send its stream only once.
        if (_retryKey is not null && RetryKey(request) != _retryKey) throw new InvalidOperationException("The sign-in handler changed the Idempotency-Key.");
        if (!CanRepeat)
        {
            // On a connection that was closed in this moment .NET itself sends a request again, also one that the service has carried out. It does not
            // when the request has a body, even an empty one.
            request.Content ??= new ByteArrayContent([]);
            return;
        }

        if (!ServiceHandler.HasLastingBody(request)) throw new InvalidOperationException("The sign-in handler supplied a body that cannot be sent again.");
        if (_retryKey is null) return;
        // A service may scope a key to the method and path. A handler can rewrite that path once and refresh the query on every attempt.
        var path = request.RequestUri!.AbsolutePath;
        _retryPath ??= path;
        if (path != _retryPath) throw new InvalidOperationException("The sign-in handler changed the service path between attempts.");
    }

    private static string? RetryKey(HttpRequestMessage request)
    {
        if (!request.Headers.TryGetValues("Idempotency-Key", out var keys)) return null;
        using var values = keys.GetEnumerator();
        if (!values.MoveNext()) return null;
        var key = values.Current;
        // Multiple header values may already have been combined into one line.
        return !values.MoveNext() && !string.IsNullOrWhiteSpace(key) && !key.Contains(',', StringComparison.Ordinal) ? key : null;
    }

    /// <summary>Directly before sending. Throws in a read-only operation.</summary>
    public void Begin(string service)
    {
        if (_effects is not null && !_hasBegun)
        {
            _effects.Begin($"call of the service '{service}'");
            _hasBegun = true;
        }

        WasTried = true;
        Answer = null;
    }

    /// <summary>
    /// The request did not fail while connecting. .NET itself sends a request without a body again on a new connection when an old one was closed, so only
    /// a request with a body has certainly not arrived. One that is sent once always has a body here.
    /// </summary>
    public void Sent(HttpRequestMessage request, Exception? failure) => _mayHaveArrived |= request.Content is null
        || failure is not HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError };

    public void End()
    {
        if (_hasBegun && !_mayHaveArrived) _effects!.Refused();
    }
}

/// <summary>Adds the credential to every attempt, and gets a new token when the service refuses the old one.</summary>
internal sealed class ServiceSignInHandler(ServiceChannel channel, CallState call, ServiceConnection connection) : DelegatingHandler(connection)
{
    internal static bool AcceptsHeader(string header)
    {
        if (header.Equals("Host", StringComparison.OrdinalIgnoreCase) || header.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)) return false;
        using var request = new HttpRequestMessage();
        return request.Headers.TryAddWithoutValidation(header, "key");
    }

    internal static bool AcceptsKey(string value) => !string.IsNullOrWhiteSpace(value) && value.All(letter => letter is >= ' ' and <= '~');

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (channel.SignIn.Header is { } header)
        {
            request.Headers.Remove(header);
            // Read again for each request, so a replaced key works at once.
            var value = channel.Settings.Key.Value;
            if (!AcceptsKey(value) || !request.Headers.TryAddWithoutValidation(header, value))
            {
                connection.Current.Value?.MissCredential();
                throw new InvalidOperationException($"{channel.Settings.Key.Path} cannot be sent in the header '{header}'.");
            }
        }

        if (channel.Tokens is not { } tokens) return await base.SendAsync(request, cancellationToken);
        var token = await SignInAsync(null);
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode is not HttpStatusCode.Unauthorized || !channel.Settings.RefreshOnUnauthorized || !ServiceHandler.HasLastingBody(request)) return response;
        // The service has forgotten the token, for example after a restart. It has done nothing with the request.
        response.Dispose();
        await SignInAsync(token);
        return await base.SendAsync(request, cancellationToken);

        async Task<string> SignInAsync(string? refused)
        {
            await call.Gate.PassAsync(cancellationToken);
            using (call.Timings.Measure(CallPart.Service))
            {
                try
                {
                    var value = await tokens.GetAsync(refused, cancellationToken);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
                    return value;
                }
                catch (PortaqorException)
                {
                    connection.Current.Value?.MissCredential();
                    throw;
                }
            }
        }
    }
}

/// <summary>The end of the chain of one call: gate, slot, time limit, size limit.</summary>
internal sealed class ServiceConnection(ServiceChannel channel, CallState call, TimeProvider time) : HttpMessageHandler
{
    // One client can have concurrent requests, and a sign-in handler can forward a copy without the original message options.
    public AsyncLocal<ServiceEffect?> Current { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Again, because the consumer's own sign-in handler can have changed the request.
        channel.Target.Check(request);
        var effect = Current.Value ?? throw new InvalidOperationException("No service request is active.");
        effect.Check(request);
        await call.Gate.PassAsync(cancellationToken);
        if (!channel.Slots.Wait(0, CancellationToken.None)) throw channel.Unavailable($"has {channel.Settings.MaxParallel} calls running, which is its limit.", retryAfter: TimeSpan.FromSeconds(1));
        var exchange = new ServiceExchange(channel.Slots, channel.Settings.Timeout, time, cancellationToken);
        try
        {
            effect.Begin(channel.Name);
            HttpResponseMessage response;
            using (call.Timings.Measure(CallPart.Service)) response = await channel.Connections.SendAsync(request, exchange.Token);
            effect.Answer = response.StatusCode;
            effect.Sent(request, null);
            return await LimitAsync(request, response, exchange, cancellationToken);
        }
        catch (OperationCanceledException exception) when (exception.InnerException is TimeoutException late && !cancellationToken.IsCancellationRequested)
        {
            // A connection that was not made within its time comes as a cancellation that holds a TimeoutException. Nothing was sent, and the service
            // cannot be reached, as when it refuses the connection.
            var failure = new HttpRequestException(HttpRequestError.ConnectionError, late.Message, exception);
            effect.Sent(request, failure);
            exchange.Dispose();
            throw failure;
        }
        catch (Exception exception)
        {
            effect.Sent(request, exception);
            var isLate = exception is OperationCanceledException && exchange.Limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            exchange.Dispose();
            if (isLate) throw new TimeoutException($"No answer within {channel.Settings.Timeout.TotalSeconds:0.#} seconds.", exception);
            throw;
        }
    }

    private async Task<HttpResponseMessage> LimitAsync(HttpRequestMessage request, HttpResponseMessage response, ServiceExchange exchange, CancellationToken cancellationToken)
    {
        // Nobody reads these bodies, so nobody would give the slot back.
        if (request.Method == HttpMethod.Head || response.Content.Headers.ContentLength == 0 || response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified)
        {
            exchange.Dispose();
            return response;
        }

        var limit = channel.Settings.MaxResponseMb * 1024L * 1024L;
        if (response.Content.Headers.ContentLength > limit)
        {
            response.Dispose();
            throw LimitedStream.TooLarge(channel.Name, limit);
        }

        var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        var content = new StreamContent(new LimitedStream(body, limit, exchange, channel.Name, call.Timings));
        foreach (var (name, values) in response.Content.Headers) content.Headers.TryAddWithoutValidation(name, values);
        response.Content = content;
        exchange.Follow(body);
        return response;
    }
}
