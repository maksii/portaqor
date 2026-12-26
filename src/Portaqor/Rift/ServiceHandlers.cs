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
internal sealed partial class ServiceHandler(ServiceChannel channel, CallState call, IRedactor redactor, ILogger logger, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    /// <summary>Makes a request that is no GET safe to repeat, as <see cref="StepContext.IdempotencyKey"/> is meant.</summary>
    private const string IdempotencyKey = "Idempotency-Key";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        channel.Target.Check(request);
        var effect = ServiceEffect.Of(call, request);
        request.Options.Set(ServiceEffect.Key, effect);
        try
        {
            var pipeline = CanRepeat(request) ? channel.Repeated : channel.Once;
            var response = await pipeline.ExecuteAsync(static async (state, token) => await state.Handler.PassOnAsync(state.Request, token), (Handler: this, Request: request), cancellationToken);
            // The status codes with which a service or the proxy before it says that it cannot answer now.
            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)) return response;
            using (response) throw channel.Unavailable($"answered {(int)response.StatusCode}.", retryAfter: channel.RetryAfter(response));
        }
        catch (BrokenCircuitException exception)
        {
            throw channel.Unavailable("has failed too often and gets no calls for a short time.", exception, exception.RetryAfter);
        }
        catch (Exception exception) when (exception is HttpRequestException or TimeoutException)
        {
            // The handler of the consumer may catch the exception, so the reason is written here.
            var reason = redactor.Redact((exception.InnerException as AddressRefusedException ?? exception).Message);
            LogFailed(logger, channel.Name, reason);
            throw channel.Unavailable($"cannot be reached: {reason}", exception);
        }
        finally
        {
            effect.End();
        }
    }

    /// <summary>A body that comes from a stream is gone after the first time.</summary>
    internal static bool HasLastingBody(HttpRequestMessage request) => request.Content is null or ByteArrayContent or ReadOnlyMemoryContent or System.Net.Http.Json.JsonContent;

    private static bool CanRepeat(HttpRequestMessage request) => HasLastingBody(request)
        && (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head
            || (request.Headers.TryGetValues(IdempotencyKey, out var keys) && keys.Any(key => !string.IsNullOrWhiteSpace(key))));

    private Task<HttpResponseMessage> PassOnAsync(HttpRequestMessage request, CancellationToken cancellationToken) => base.SendAsync(request, cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The service {Service} cannot be reached: {Reason}")]
    private static partial void LogFailed(ILogger logger, string service, string reason);
}

/// <summary>Whether a request may have changed something at the service. Reported once, however often it is sent.</summary>
/// <remarks><c>effects</c>: Null for a request that is no effect.</remarks>
internal sealed class ServiceEffect(CallEffects? effects)
{
    public static readonly HttpRequestOptionsKey<ServiceEffect> Key = new("Portaqor.Effect");

    private bool _hasBegun;
    private bool _mayHaveArrived;

    /// <summary>Reading is no effect, and neither is a question of a rule, such as the POST to a CAPTCHA provider.</summary>
    public static ServiceEffect Of(CallState call, HttpRequestMessage request) =>
        new(call.IsCheck || request.Method == HttpMethod.Get || request.Method == HttpMethod.Head ? null : call.Effects);

    /// <summary>Directly before sending. Throws in a read-only operation.</summary>
    public void Begin(string service)
    {
        if (effects is null || _hasBegun) return;
        effects.Begin($"call of the service '{service}'");
        _hasBegun = true;
    }

    /// <summary>
    /// The request did not fail while connecting. .NET itself sends a request without a body again on a new connection when an old one was closed, so only
    /// a request with a body has certainly not arrived.
    /// </summary>
    public void Sent(HttpRequestMessage request, Exception? failure) => _mayHaveArrived |= request.Content is null
        || failure is not HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError };

    public void End()
    {
        if (_hasBegun && !_mayHaveArrived) effects!.Refused();
    }
}

/// <summary>Adds the credential to every attempt, and gets a new token when the service refuses the old one.</summary>
internal sealed class ServiceSignInHandler(ServiceChannel channel, CallState call, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (channel.SignIn.Header is { } header)
        {
            request.Headers.Remove(header);
            // Read again for each request, so a replaced key works at once.
            if (!request.Headers.TryAddWithoutValidation(header, channel.Settings.Key.Value))
                throw new InvalidOperationException($"{channel.Settings.Key.Path} cannot be sent in the header '{header}'.");
        }

        if (channel.Tokens is not { } tokens) return await base.SendAsync(request, cancellationToken);
        var token = await SignInAsync(null);
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode is not HttpStatusCode.Unauthorized || !ServiceHandler.HasLastingBody(request)) return response;
        // The service has forgotten the token, for example after a restart. It has done nothing with the request.
        response.Dispose();
        await SignInAsync(token);
        return await base.SendAsync(request, cancellationToken);

        async Task<string> SignInAsync(string? refused)
        {
            await call.Gate.PassAsync(cancellationToken);
            using (call.Timings.Measure(CallPart.Service))
            {
                var value = await tokens.GetAsync(refused, cancellationToken);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
                return value;
            }
        }
    }
}

/// <summary>The end of the chain of one call: gate, slot, time limit, size limit.</summary>
internal sealed class ServiceConnection(ServiceChannel channel, CallState call, TimeProvider time) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Again, because the consumer's own sign-in handler can have changed the request.
        channel.Target.Check(request);
        await call.Gate.PassAsync(cancellationToken);
        if (!channel.Slots.Wait(0, CancellationToken.None)) throw channel.Unavailable($"has {channel.Settings.MaxParallel} calls running, which is its limit.", retryAfter: TimeSpan.FromSeconds(1));
        var exchange = new ServiceExchange(channel.Slots, channel.Settings.Timeout, time, cancellationToken);
        var effect = request.Options.TryGetValue(ServiceEffect.Key, out var known) ? known : ServiceEffect.Of(call, request);
        try
        {
            effect.Begin(channel.Name);
            HttpResponseMessage response;
            using (call.Timings.Measure(CallPart.Service)) response = await channel.Connections.SendAsync(request, exchange.Token);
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
