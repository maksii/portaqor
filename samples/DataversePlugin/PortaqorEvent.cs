using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using Microsoft.Xrm.Sdk;

namespace Sample.DataversePlugin;

/// <summary>One registered hook. Choose the caller, event name and data contract in plug-in code.</summary>
internal sealed class PortaqorEvent<T>
{
    private readonly Guid _organization;
    private readonly Uri _address;
    private readonly string? _key;
    private readonly string? _scope;
    private readonly Func<HttpMessageHandler> _transport;

    public PortaqorEvent(string unsecure, string secure, string caller, string eventName, Func<HttpMessageHandler>? transport = null)
    {
        var parts = secure?.Split(' ');
        if (!Guid.TryParse(unsecure, out _organization) || _organization == Guid.Empty ||
            parts is not { Length: 2 or 3 } || Uri.CheckHostName(parts[0]) != UriHostNameType.Dns || !parts[0].Contains('.') ||
            !IsName(caller) || !IsName(eventName))
            throw new InvalidPluginExecutionException("Check the organization ID, secure host and registered hook.");

        if (parts.Length == 3 && parts[1] == "managed" && Guid.TryParseExact(parts[2], "D", out var api) && api != Guid.Empty)
            _scope = $"api://{api:D}/.default";
        else if (parts.Length == 2 && parts[1].Length >= 32 && !parts[1].Any(c => c is < '!' or > '~' or ','))
            _key = parts[1];
        else
            throw new InvalidPluginExecutionException("Check the API application ID or key in secure configuration.");

        _address = new Uri($"https://{parts[0]}/v1/hooks/{caller}/{eventName}");
        _transport = transport ?? (() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    private static bool IsName(string name) =>
        name.Length > 0 && name[0] is >= 'a' and <= 'z' &&
        name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '_');

    public string Send(IServiceProvider services, IPluginExecutionContext context, T payload)
    {
        // A copied environment may still have the original step configuration.
        if (context.OrganizationId != _organization)
            throw new InvalidPluginExecutionException("This step belongs to another organization.");

        using var buffer = new MemoryStream();
        new DataContractJsonSerializer(typeof(T)).WriteObject(buffer, payload);
        using var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var client = new HttpClient(_transport())
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 4096,
        };
        client.DefaultRequestHeaders.ConnectionClose = true;
        if (_key != null) client.DefaultRequestHeaders.Add("x-api-key", _key);
        else client.DefaultRequestHeaders.Authorization = Authorize(services, _scope!);
        try
        {
            // Complete the HTTP call before returning from IPlugin.Execute. The worker runs separately.
            using var response = client.PostAsync(_address, content).GetAwaiter().GetResult();
            if ((int)response.StatusCode is 408 or 429 or >= 500) throw Unconfirmed(context);
            if (response.StatusCode != HttpStatusCode.Accepted)
                throw new InvalidPluginExecutionException("Portaqor refused the event. Check the caller and event registration.");

            if (response.Content is null) throw Unconfirmed(context);
            using var body = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            var receipt = (Receipt?)new DataContractJsonSerializer(typeof(Receipt)).ReadObject(body);
            if (receipt?.Reference is not { Length: 9 } reference || reference[4] != '-' ||
                reference.Remove(4, 1).Any(c => !"0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(c)))
                throw Unconfirmed(context);
            return reference;
        }
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException or SerializationException or IOException)
        {
            // Do not surface transport details, headers or response text to the log or the caller.
            throw Unconfirmed(context);
        }
    }

    private static AuthenticationHeaderValue Authorize(IServiceProvider services, string scope)
    {
        try
        {
            if (services.GetService(typeof(IManagedIdentityService)) is IManagedIdentityService identity)
            {
                var token = identity.AcquireToken(new[] { scope });
                if (!string.IsNullOrWhiteSpace(token)) return new AuthenticationHeaderValue("Bearer", token);
            }
        }
        catch (Exception)
        {
            // Dataverse identity faults can contain sensitive data. Never relay them or try another credential.
            throw new InvalidPluginExecutionException("Could not acquire the plug-in application token.");
        }
        throw new InvalidPluginExecutionException("Check the managed identity associated with this assembly.");
    }

    private static InvalidPluginExecutionException Unconfirmed(IPluginExecutionContext context)
    {
        const string message = "Event delivery could not be confirmed. Retry with the same request ID.";
        return context.Mode == 1
            ? new InvalidPluginExecutionException(OperationStatus.Retry, 0, message)
            : new InvalidPluginExecutionException(message);
    }
}

[DataContract]
public sealed class Receipt
{
    [DataMember(Name = "reference", IsRequired = true)]
    public string? Reference { get; set; }
}
