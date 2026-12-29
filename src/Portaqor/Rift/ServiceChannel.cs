using System.Net;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Portaqor.Configuration;
using Portaqor.Definitions;

namespace Portaqor.Rift;

/// <summary>What all calls of one service share: connections, slots, retries, circuit breaker and token.</summary>
internal sealed partial class ServiceChannel : IDisposable
{
    /// <summary>A service that asks for a longer wait gets it from the job or the page, not from a call that holds a worker.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;

    public ServiceChannel(ServiceDefinition definition, OutboundTransport transport, Func<HttpMessageInvoker, ServiceTokens?> tokens, TimeProvider time, ILogger logger)
    {
        _time = time;
        Name = definition.Name;
        Health = new ServiceHealth(time);
        SignIn = definition.SignIn;
        Settings = definition.Settings;
        Target = new ServiceTarget(Name, Settings.Url, definition.Questions, definition.Changes);
        Slots = new SemaphoreSlim(Settings.MaxParallel);
        Connections = new HttpMessageInvoker(transport.Create(Settings.AllowedNetworks));
        Tokens = tokens(Connections);
        Once = new ResiliencePipelineBuilder<HttpResponseMessage> { TimeProvider = time }
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
            {
                FailureRatio = 0.5,
                MinimumThroughput = 10,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromSeconds(15),
                ShouldHandle = arguments => ValueTask.FromResult(IsOutage(arguments.Outcome.Exception) || arguments.Outcome.Result?.StatusCode >= HttpStatusCode.InternalServerError),
                OnOpened = _ =>
                {
                    LogBreak(logger, Name);
                    return default;
                },
                OnClosed = _ =>
                {
                    LogWorks(logger, Name);
                    return default;
                },
            })
            .Build();
        Repeated = Settings.MaxRetries == 0 ? Once : new ResiliencePipelineBuilder<HttpResponseMessage> { TimeProvider = time }
            .AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = Settings.MaxRetries,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(500),
                MaxDelay = LongestWait,
                ShouldHandle = arguments => ValueTask.FromResult(IsOutage(arguments.Outcome.Exception) || (arguments.Outcome.Result is { } response && IsWorthRepeating(response))),
                DelayGenerator = arguments => ValueTask.FromResult(arguments.Outcome.Result is { } response ? RetryAfter(response) : null),
            })
            .AddPipeline(Once)
            .Build();
    }

    public string Name { get; }

    public ServiceHealth Health { get; }

    public ServiceSignIn SignIn { get; }

    public ServiceSettings Settings { get; }

    public ServiceTarget Target { get; }

    public SemaphoreSlim Slots { get; }

    public HttpMessageInvoker Connections { get; }

    /// <summary>Null when the sign-in needs no token.</summary>
    public ServiceTokens? Tokens { get; }

    /// <summary>For a request that must not be sent twice.</summary>
    public ResiliencePipeline<HttpResponseMessage> Once { get; }

    /// <summary>For a request that may be sent again. It shares the circuit breaker.</summary>
    public ResiliencePipeline<HttpResponseMessage> Repeated { get; }

    public PortaqorException Unavailable(string reason, Exception? cause = null, TimeSpan? retryAfter = null) =>
        new(ErrorCode.Unavailable, $"The service '{Name}' {reason}", cause) { RetryAfter = retryAfter };

    /// <summary>How long the service asks to wait.</summary>
    public TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter is not { } header ? null : header.Delta ?? header.Date - _time.GetUtcNow();
        return wait is { } value ? TimeSpan.FromTicks(Math.Clamp(value.Ticks, 0, TimeSpan.TicksPerDay)) : null;
    }

    public void Dispose()
    {
        Connections.Dispose();
        Slots.Dispose();
    }

    private bool IsWorthRepeating(HttpResponseMessage response) =>
        (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || response.StatusCode >= HttpStatusCode.InternalServerError)
        && !(RetryAfter(response) > LongestWait);

    private static bool IsOutage(Exception? exception) => exception is TimeoutException or HttpRequestException { InnerException: not AddressRefusedException };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The service {Service} fails so often that it gets no calls for a short time.")]
    private static partial void LogBreak(ILogger logger, string service);

    [LoggerMessage(Level = LogLevel.Information, Message = "The service {Service} works again.")]
    private static partial void LogWorks(ILogger logger, string service);
}
