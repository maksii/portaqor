// Compile this source in your Dataverse plug-in project. The sample SDK project checks the SDK calls at build time.
using System;
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Xrm.Sdk;

namespace Sample.Sdk;

/// <summary>Asynchronous post-operation step on smp_RequestReview. Keep the destination in trusted code.</summary>
public sealed class RequestReview : IPlugin
{
    private static readonly Uri Address = new Uri("https://backend.example.com/v1/hooks/plugin/order.review");
    private readonly Guid _organization;
    private readonly string _key;

    public RequestReview(string unsecure, string secure)
    {
        if (!Guid.TryParse(unsecure, out _organization) || _organization == Guid.Empty || string.IsNullOrWhiteSpace(secure))
            throw new InvalidPluginExecutionException("Configure the organization ID and the secure key.");
        _key = secure;
    }

    public void Execute(IServiceProvider serviceProvider)
    {
        var context = serviceProvider.GetService(typeof(IPluginExecutionContext)) as IPluginExecutionContext;
        if (context == null || context.OrganizationId != _organization || context.Mode != 1 || context.Stage != 40 ||
            context.MessageName != "smp_RequestReview" || context.IsInTransaction)
            throw new InvalidPluginExecutionException("Check the organization, message and asynchronous step registration.");

        var order = Parameter(context, "OrderId");
        var request = Parameter(context, "RequestId");
        using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) })
        using (var body = new StringContent($"{{\"OrderId\":\"{order:D}\",\"RequestId\":\"{request:D}\"}}", Encoding.UTF8, "application/json"))
        {
            client.DefaultRequestHeaders.ConnectionClose = true;
            client.DefaultRequestHeaders.Add("x-api-key", _key);
            try
            {
                using (var response = client.PostAsync(Address, body).GetAwaiter().GetResult())
                {
                    if (response.StatusCode == HttpStatusCode.Accepted) return;
                    if ((int)response.StatusCode >= 500 || (int)response.StatusCode == 429 || response.StatusCode == HttpStatusCode.RequestTimeout)
                        throw Retry();
                    throw new InvalidPluginExecutionException("The review was refused. Check the caller, key and body.");
                }
            }
            catch (HttpRequestException) { throw Retry(); }
            catch (OperationCanceledException) { throw Retry(); }
        }
    }

    private static Guid Parameter(IPluginExecutionContext context, string name)
    {
        if (context.InputParameters.TryGetValue(name, out var value) && value is Guid id && id != Guid.Empty) return id;
        throw new InvalidPluginExecutionException("An order review needs OrderId and RequestId.");
    }

    private static InvalidPluginExecutionException Retry() =>
        new InvalidPluginExecutionException(OperationStatus.Retry, 0, "Review delivery failed. Retry the same request.");
}
