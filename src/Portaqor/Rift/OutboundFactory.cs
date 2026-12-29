using System.Collections.Frozen;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portaqor.Calls;
using Portaqor.Definitions;
using Portaqor.Scry;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <inheritdoc cref="IOutboundFactory"/>
internal sealed class OutboundFactory : IOutboundFactory, IDisposable
{
    private readonly FrozenDictionary<string, ServiceChannel> _services;
    private readonly HttpMessageInvoker _identity = new(OutboundTransport.CreateUnchecked());
    private readonly Registrations _registrations;
    private readonly IJobStarter _jobs;
    private readonly IRedactor _redactor;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    public OutboundFactory(
        Registrations registrations, OutboundTransport transport, ClientCertificates certificates, IConfiguration configuration, IJobStarter jobs,
        IRedactor redactor, TimeProvider time, ILogger<OutboundFactory> logger)
    {
        (_registrations, _jobs, _redactor, _time, _logger) = (registrations, jobs, redactor, time, logger);
        _services = registrations.Services.ToFrozenDictionary(
            entry => entry.Key,
            entry => new ServiceChannel(entry.Value, transport, sender => Tokens(entry.Value, sender), time, logger),
            StringComparer.Ordinal);

        ServiceTokens? Tokens(ServiceDefinition service, HttpMessageInvoker sender) => service.SignIn.Kind switch
        {
            ServiceSignInKind.ClientCredentials => new ServiceTokens(
                service.Name, service.Settings, sender, () => TokenRequests.ClientCredentials(service.Settings, _ => certificates.CreateAssertion(service.Name, service.Settings)), time),
            ServiceSignInKind.ManagedIdentity => new ServiceTokens(service.Name, service.Settings, _identity, () => TokenRequests.ManagedIdentity(service.Settings, name => configuration[name]), time),
            _ => null,
        };
    }

    /// <summary>The services that were called in the last minutes.</summary>
    public IReadOnlyList<ServiceReport> Health() => [.. _services.Values.Select(service => service.Health.Read(service.Name)).OfType<ServiceReport>().OrderBy(report => report.Name, StringComparer.Ordinal)];

    public IWebhooks CreateWebhooks(CallState call) => new Webhooks(call, _registrations, _jobs, _time);

    public HttpClient CreateClient(CallState call, string service)
    {
        if (!_services.TryGetValue(service, out var channel)) throw new InvalidOperationException($"The service '{service}' is not registered.");
        var connection = new ServiceConnection(channel, call, _time);
        HttpMessageHandler chain;
        if (channel.SignIn.CreateHandler is { } create)
        {
            // From the scope of the call, which also disposes it.
            var own = create(call.Services);
            own.InnerHandler = connection;
            chain = own;
        }
        else
        {
            chain = new ServiceSignInHandler(channel, call, connection);
        }

        return new HttpClient(new ServiceHandler(channel, call, _redactor, _time, _logger, chain, connection), disposeHandler: false)
        {
            BaseAddress = channel.Settings.Url,
            // Each attempt has its own limit, and the call has one for everything.
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public void Dispose()
    {
        foreach (var service in _services.Values) service.Dispose();
        _identity.Dispose();
    }
}
