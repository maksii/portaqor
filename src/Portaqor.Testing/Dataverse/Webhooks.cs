using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Portaqor.Testing;

/// <summary>One attempt to deliver an event.</summary>
/// <param name="Message"><c>Create</c>, <c>Update</c>, <c>Delete</c>, <c>Associate</c> or <c>Disassociate</c>.</param>
/// <param name="Row">ID of the row. For a link, that of the row the request started from.</param>
/// <param name="Body">The body as sent.</param>
/// <param name="Status">Answer of the receiver, or 0 when it could not be reached.</param>
public sealed record WebhookDelivery(string Message, Guid Row, string Body, int Status);

public sealed partial class FakeDataverse
{
    // Above this size Dataverse leaves out the row and its images.
    private const int LargestEvent = 256 * 1024;

    private sealed record Step(Guid Id, Uri Url, string? Table, string Message, string? Header, string? Value);

    private readonly List<Step> _steps = [];
    private readonly List<WebhookDelivery> _deliveries = [];
    private readonly HashSet<Task> _running = [];
    private readonly HttpClient _sender = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>
    /// Registers an asynchronous step that sends an event for every change of a table, as a Dataverse webhook does. An answer of 502, 503 or 504 is
    /// repeated once and at once with the same content; every other failure loses the event.
    /// </summary>
    /// <param name="table">Logical name of the table, or null for <c>Associate</c> and <c>Disassociate</c>, which are sent for every relationship.</param>
    /// <param name="message"><c>Create</c>, <c>Update</c>, <c>Delete</c>, <c>Associate</c> or <c>Disassociate</c>.</param>
    /// <param name="url">Receiver.</param>
    /// <param name="header">Name of the header with the key.</param>
    /// <param name="value">The key.</param>
    /// <returns>ID of the step, which every event names as <c>OwningExtension</c>.</returns>
    public Guid AddWebhook(string? table, string message, Uri url, string? header = null, string? value = null)
    {
        lock (Store.Gate)
        {
            var step = new Step(StableId.For($"step/{Name}/{table}/{message}/{url}"), url, table, message, header, value);
            _steps.Add(step);
            return step.Id;
        }
    }

    /// <summary>All attempts so far, in the order in which they ended.</summary>
    public IReadOnlyList<WebhookDelivery> WebhookDeliveries
    {
        get
        {
            lock (_deliveries) return [.. _deliveries];
        }
    }

    /// <summary>Waits until every event so far was delivered or given up.</summary>
    public Task WebhooksSentAsync()
    {
        lock (_running) return Task.WhenAll(_running);
    }

    internal void Changed(string message, DataverseRow row, Dictionary<string, object?> values, Guid user)
    {
        if (_steps.Count == 0) return;
        var self = new Reference(row.Table.Name, row.Id);
        // A create names every column of the new row, an update only what was sent and what the server set.
        var changed = (message == "Create" ? row.Values : values.Concat(row.Values.Where(v => v.Key.StartsWith("modified", StringComparison.Ordinal))))
            // Observed: this column is sent even when it is empty.
            .Append(KeyValuePair.Create("modifiedonbehalfby", row["modifiedonbehalfby"])).DistinctBy(v => v.Key);
        var target = message == "Delete" ? Point(self) : new JsonObject
        {
            ["__type"] = "Entity:http://schemas.microsoft.com/xrm/2011/Contracts",
            ["Attributes"] = new JsonArray([Pair(row.Table.Id, row.Id.ToString("D")), .. changed.Select(v => (JsonNode)Pair(v.Key, Contract(row.Table.Columns[v.Key], v.Value)))]),
            ["EntityState"] = null, ["FormattedValues"] = new JsonArray(), ["Id"] = row.Id.ToString("D"), ["KeyAttributes"] = new JsonArray(),
            ["LogicalName"] = row.Table.Name, ["RelatedEntities"] = new JsonArray(),
            // Really empty: a receiver has to read the row to know its version.
            ["RowVersion"] = null,
        };
        Raise(message, row.Table.Name, self, self, user, Pair("Target", target));
    }

    internal void Linked(string message, ManyToMany relationship, Guid first, Guid second, Guid user, bool fromSecond)
    {
        if (_steps.Count == 0) return;
        var (from, to) = (new Reference(relationship.First, first), new Reference(relationship.Second, second));
        if (fromSecond) (from, to) = (to, from);
        // Observed: these events have no primary row, only parameters.
        Raise(message, null, from, new Reference("none", Guid.Empty), user, Pair("Target", Point(from)),
            Pair("Relationship", new JsonObject
            {
                ["__type"] = "Relationship:http://schemas.microsoft.com/xrm/2011/Contracts", ["SchemaName"] = relationship.SchemaName, ["PrimaryEntityRole"] = null,
            }), Pair("RelatedEntities", new JsonArray(Point(to))));
    }

    private void Raise(string message, string? table, Reference row, Reference primary, Guid user, params JsonNode[] parameters)
    {
        foreach (var step in _steps.Where(s => s.Table == table && s.Message == message))
        {
            var correlation = Engine.Current?.Correlation ?? Guid.NewGuid();
            var body = Event(step, primary, user, correlation, [.. parameters.Select(p => p.DeepClone())]);
            Store.AfterCommit(() =>
            {
                var task = Task.Run(() => SendAsync(step, row, body, correlation));
                lock (_running) _running.Add(task);
                task.ContinueWith(done =>
                {
                    lock (_running) _running.Remove(done);
                }, TaskScheduler.Default);
            });
        }
    }

    private async Task SendAsync(Step step, Reference row, JsonObject body, Guid correlation)
    {
        var text = body.ToJsonString();
        var tooLarge = Encoding.UTF8.GetByteCount(text) > LargestEvent;
        if (tooLarge)
        {
            foreach (var part in new[] { "InputParameters", "ParentContext", "PreEntityImages", "PostEntityImages" }) body.Remove(part);
            text = body.ToJsonString();
        }
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, step.Url) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
            request.Headers.TryAddWithoutValidation("x-ms-dynamics-organization", Name);
            request.Headers.TryAddWithoutValidation("x-ms-dynamics-entity-name", row.Table);
            request.Headers.TryAddWithoutValidation("x-ms-dynamics-request-name", step.Message);
            request.Headers.TryAddWithoutValidation("x-ms-correlation-request-id", correlation.ToString("D"));
            if (tooLarge) request.Headers.TryAddWithoutValidation("x-ms-dynamics-msg-size-exceeded", "true");
            if (step.Header is not null) request.Headers.TryAddWithoutValidation(step.Header, step.Value);
            var status = 0;
            try
            {
                using var response = await _sender.SendAsync(request);
                status = (int)response.StatusCode;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            {
                // A receiver that is down loses the event. Change tracking must find it.
            }
            lock (_deliveries) _deliveries.Add(new WebhookDelivery(step.Message, row.Id, text, status));
            if ((HttpStatusCode)status is not (HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)) return;
        }
    }

    [SuppressMessage("Maintainability", "CA1507:Use nameof to express symbol names", Justification = "The names of Dataverse must not follow a renamed property.")]
    private JsonObject Event(Step step, Reference primary, Guid user, Guid correlation, JsonNode[] parameters)
    {
        var variables = new JsonArray(Pair("IsAutoTransact", true));
        if (Engine.Current?.Tag is { } tag) variables.Add((JsonNode)Pair("tag", tag));
        return new JsonObject
        {
            ["BusinessUnitId"] = BusinessUnitId.ToString("D"),
            ["CorrelationId"] = correlation.ToString("D"),
            ["Depth"] = 1,
            ["InitiatingUserId"] = user.ToString("D"),
            ["InputParameters"] = new JsonArray(parameters),
            ["IsExecutingOffline"] = false,
            ["IsInTransaction"] = false,
            ["IsOfflinePlayback"] = false,
            ["IsolationMode"] = 1,
            ["MessageName"] = step.Message,
            ["Mode"] = 1,
            ["OperationCreatedOn"] = $"/Date({Time.GetUtcNow().ToUnixTimeMilliseconds()}+0000)/",
            ["OperationId"] = Guid.NewGuid().ToString("D"),
            ["OrganizationId"] = OrganizationId.ToString("D"),
            ["OrganizationName"] = Name,
            ["OutputParameters"] = step.Message == "Create" ? new JsonArray(Pair("id", primary.Id.ToString("D"))) : [],
            ["OwningExtension"] = Point(new Reference("sdkmessageprocessingstep", step.Id), typed: false),
            ["ParentContext"] = null,
            ["PostEntityImages"] = new JsonArray(),
            ["PreEntityImages"] = new JsonArray(),
            ["PrimaryEntityId"] = primary.Id.ToString("D"),
            ["PrimaryEntityName"] = primary.Table,
            ["RequestId"] = Guid.NewGuid().ToString("D"),
            ["SecondaryEntityName"] = "none",
            ["SharedVariables"] = variables,
            ["Stage"] = 40,
            // Observed: a deletion names SYSTEM here, so only InitiatingUserId tells who did it.
            ["UserId"] = (step.Message == "Delete" ? SystemUserId : user).ToString("D"),
        };
    }

    private static JsonObject Pair(string key, JsonNode? value) => new() { ["key"] = key, ["value"] = value };

    [SuppressMessage("Maintainability", "CA1507:Use nameof to express symbol names", Justification = "The names of Dataverse must not follow a renamed property.")]
    private static JsonObject Point(Reference reference, bool typed = true)
    {
        var json = new JsonObject
        {
            ["Id"] = reference.Id.ToString("D"), ["KeyAttributes"] = new JsonArray(), ["LogicalName"] = reference.Table, ["Name"] = null, ["RowVersion"] = null,
        };
        if (typed) json.Insert(0, "__type", "EntityReference:http://schemas.microsoft.com/xrm/2011/Contracts");
        return json;
    }

    private static JsonNode? Contract(ColumnModel column, object? value) => value switch
    {
        Reference reference => Point(reference),
        DateTime time => $"/Date({new DateTimeOffset(time).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)})/",
        int number when column.Type is ColumnType.Choice or ColumnType.State or ColumnType.Status =>
            new JsonObject { ["__type"] = "OptionSetValue:http://schemas.microsoft.com/xrm/2011/Contracts", ["Value"] = number },
        _ => Values.ToJson(value),
    };
}
