using System.Buffers;
using System.Text;
using System.Text.Json;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Rift;

/// <summary><see cref="PortaqorContext.Webhooks"/> of one call.</summary>
internal sealed class Webhooks(CallState call, Registrations registrations, IJobStarter jobs, TimeProvider time) : IWebhooks
{
    private const int LargestBody = 1024 * 1024;

    // One for each endpoint. The ID is made here, so a repeated unit of work adds nothing.
    private const string Add = """
        INSERT INTO portaqor.webhook_delivery (id, environment, site, endpoint, event_type, contact_id, body, job_id)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
        ON CONFLICT (id) DO NOTHING
        """;

    public Task SendAsync<TPayload>(TPayload payload, CancellationToken cancellationToken) where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!registrations.WebhooksByType.TryGetValue(typeof(TPayload), out var webhook))
            throw new InvalidOperationException($"{typeof(TPayload).Name} is not registered as a webhook.");
        var body = Write(webhook, payload);
        var deliveries = new List<(WebhookEndpointSettings Endpoint, SiteRuntime Site)>();
        foreach (var endpoint in webhook.Endpoints)
        {
            // Once for each receiver, also when the event that caused it concerns several sites.
            if (call.Sites.FirstOrDefault(site => endpoint.Sites.Count == 0 || endpoint.Sites.Contains(site.Name)) is { } site) deliveries.Add((endpoint, site));
        }

        return call.SaveAsync("webhook", work =>
        {
            foreach (var (endpoint, site) in deliveries)
            {
                var id = Guid.CreateVersion7();
                var start = WebhookJob.Create(id, endpoint, site, call.Reference);
                work.Add(WorkPhase.Write, Add,
                [
                    DbValue.Of(id), DbValue.Of(site.Environment.Name), DbValue.Of(site.Name), DbValue.Of(endpoint.Name), DbValue.Of(webhook.Type),
                    DbValue.Of(call.Originator.ContactId), DbValue.Of(body), DbValue.Of(start.Id),
                ]);
                jobs.Add(work, start);
            }
        }, cancellationToken);
    }

    /// <summary>The form that Standard Webhooks recommends. The type tells a receiver of several kinds what it has got.</summary>
    private string Write(WebhookDefinition webhook, object payload)
    {
        var data = webhook.Content.Write(payload);
        if (data.Length > LargestBody) throw TooLarge(webhook.Type);
        // Allow room for the name and timestamp. The writer validates the payload and writes directly into the final UTF-8 envelope.
        var buffer = new ArrayBufferWriter<byte>(data.Length + 256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", webhook.Type);
            writer.WriteString("timestamp", time.GetUtcNow());
            writer.WritePropertyName("data");
            writer.WriteRawValue(data);
            writer.WriteEndObject();
        }

        if (buffer.WrittenCount > LargestBody) throw TooLarge(webhook.Type);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static InvalidOperationException TooLarge(string type) =>
        new($"The webhook '{type}' is larger than 1 MB. Send an ID, and let the receiver ask for the rest.");
}

/// <summary>The job that sends one delivery.</summary>
/// <remarks><c>Delivery</c>: The only input. Everything else is read when the job runs, so an erased delivery is not sent.</remarks>
internal sealed record WebhookJob(Guid Delivery)
{
    /// <summary>
    /// The originator is Portaqor itself, also when a contact caused it: deliveries that wait for days would fill the contact's limit of unfinished jobs.
    /// </summary>
    public static JobStart Create(Guid delivery, WebhookEndpointSettings endpoint, SiteRuntime site, string reference) => new()
    {
        Id = Guid.CreateVersion7(),
        Type = WorkNames.Webhook(endpoint.Name),
        Version = 1,
        MaxFailures = endpoint.Attempts,
        Sites = [site],
        Originator = new Originator(OriginatorKind.System, Name: WorkNames.WebhookOriginator),
        Reference = reference,
        TraceId = System.Diagnostics.Activity.Current?.TraceId.ToHexString(),
        Input = JsonSerializer.SerializeToUtf8Bytes(new WebhookJob(delivery), PortaqorJson.Plain),
    };

    public static WebhookJob Read(ReadOnlyMemory<byte> input) =>
        JsonSerializer.Deserialize<WebhookJob>(input.Span, PortaqorJson.Plain) ?? throw new PermanentJobException("The job names no delivery.");
}
