using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Portaqor.Definitions;
using Portaqor.Pipeline;
using Portaqor.Tether;

namespace Portaqor.Rift;

/// <summary>
/// What Portaqor needs of the body of a Dataverse webhook, the <c>RemoteExecutionContext</c> of the step. Its form is that of recorded
/// webhooks.
/// </summary>
/// <remarks>
/// <c>EventId</c>: The same when Dataverse sends the event a second time.<br/>
/// <c>Depth</c>: 1 for a change that a client made, more for one that a plug-in or workflow made because of it.
/// </remarks>
internal sealed record DataverseMessage(Guid OrganizationId, string EventId, int Depth, Guid InitiatingUserId, DataverseChange? Change, ReadOnlyMemory<byte> Parameters = default)
{
    // The contexts of plug-ins that called each other stand inside each other.
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 256, AllowDuplicateProperties = false };

    /// <summary>
    /// A change made directly by Portaqor. A change that a plug-in made because of it is another one and arrives. So does a change that cannot be
    /// proved to be an own one: a handler must tolerate an extra event, and could not know of a missing one.
    /// </summary>
    public bool IsOwn(ApplicationIdentity own) => Depth == 1 && (InitiatingUserId == own.PagesUserId || InitiatingUserId == own.JobsUserId);

    // Keep the initiating system user's ID out of the longer-lived duplicate register.
    public static string PluginId(IDataversePluginEvent input) =>
        Convert.ToHexStringLower(KeyHash.Of(input.OrganizationId.ToByteArray(), input.InitiatingUserId.ToByteArray(), input.RequestId.ToByteArray()));

    /// <summary>Throws <see cref="ErrorCode.Invalid"/>.</summary>
    public static DataverseMessage Read(ReadOnlyMemory<byte> body, EventDefinition? definition = null)
    {
        try
        {
            using var document = JsonDocument.Parse(body, Options);
            return Read(document.RootElement, definition);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            throw Invalid("The body is not that of a Dataverse webhook.", exception);
        }
    }

    private static DataverseMessage Read(JsonElement root, EventDefinition? definition)
    {
        var message = Text(root, "MessageName");
        var (organization, step) = (Id(root, "OrganizationId"), Id(root.GetProperty("OwningExtension"), "Id"));
        var operation = Operation(root);
        var depth = root.GetProperty(nameof(Depth)).GetInt32();
        var user = Id(root, "InitiatingUserId");
        var time = Date(Text(root, "OperationCreatedOn"));
        var key = $"{organization:D}|{operation:D}|{step:D}|{message}";
        if ((definition?.Action is not null || definition?.Table is not null) && (step == Guid.Empty || user == Guid.Empty || depth < 1))
            throw Invalid("The event is missing its step, initiating user or depth.");
        if (definition?.Action is { } action)
            return new DataverseMessage(organization, key, depth, user, null, ActionParameters(root, message, action));

        // Above 256 KB Dataverse leaves out the parameters. The row is still named.
        var target = Parameter(root, "Target");
        var row = ChangedRow(root, target, definition?.Table, message);
        return new DataverseMessage(organization, $"{key}|{row.Id:D}", depth, user, new DataverseChange(message, row, Columns(target), time));
    }

    private static Guid Operation(JsonElement root)
    {
        // Only an asynchronous step has a system job. A synchronous one has at least its request.
        var job = Id(root, "OperationId");
        if (job != Guid.Empty) return job;
        var id = root.TryGetProperty("RequestId", out var request) && request.ValueKind is JsonValueKind.String ? request.GetGuid() : Guid.Empty;
        return id != Guid.Empty ? id : throw Invalid("The event names neither its system job nor its request.");
    }

    private static ReadOnlyMemory<byte> ActionParameters(JsonElement root, string message, DataverseActionDefinition action)
    {
        if (message != action.Message || Id(root, "PrimaryEntityId") != Guid.Empty || root.GetProperty("PrimaryEntityName").GetString() is not ("none" or "" or null))
            throw Invalid("Expected the registered unbound Dataverse action.");
        return Project(root.GetProperty("InputParameters"), action.Parameters);
    }

    private static RowReference ChangedRow(JsonElement root, JsonElement? target, string? table, string message)
    {
        var row = new RowReference(Text(root, "PrimaryEntityName"), Id(root, "PrimaryEntityId"));
        if (table is not null) CheckTarget(row, target, table);
        // A link has no primary row, only the one that it starts from.
        if (row.Id == Guid.Empty && target is { } from) row = new RowReference(Text(from, "LogicalName"), Id(from, "Id"));
        if (row.Id == Guid.Empty) throw Invalid($"The event names no row. Register webhooks for single messages, not for {message}Multiple.");
        return row;
    }

    private static void CheckTarget(RowReference row, JsonElement? target, string table)
    {
        // The target can supply a missing primary row, but cannot override a named table or row.
        if (row.Table != table && !(row.Table == "none" && row.Id == Guid.Empty))
            throw Invalid("The Dataverse change is for another table.");
        if (target is not { } entity) return;
        if (Text(entity, "LogicalName") != table) throw Invalid("The Dataverse target is for another table.");
        if (row.Id == Guid.Empty) return;
        var id = Id(entity, "Id");
        if (id != Guid.Empty && id != row.Id) throw Invalid("The Dataverse target names a different row.");
    }

    private static string[] Columns(JsonElement? target)
    {
        if (target is not { } changed || !changed.TryGetProperty("Attributes", out var attributes)) return [];
        var columns = new string[attributes.GetArrayLength()];
        var index = 0;
        foreach (var column in attributes.EnumerateArray()) columns[index++] = Text(column, "key");
        return columns;
    }

    // RemoteExecutionContext uses key/value pairs. Keep only parameters named by the application's contract.
    private static ReadOnlyMemory<byte> Project(JsonElement parameters, FrozenSet<string> names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        foreach (var pair in parameters.EnumerateArray())
        {
            var name = Text(pair, "key");
            if (!names.Contains(name)) continue;
            if (!seen.Add(name)) throw Invalid("A Dataverse action parameter occurs more than once.");
            writer.WritePropertyName(name);
            pair.GetProperty("value").WriteTo(writer);
        }

        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenMemory;
    }

    private static JsonElement? Parameter(JsonElement root, string name)
    {
        if (!root.TryGetProperty("InputParameters", out var parameters) || parameters.ValueKind is not JsonValueKind.Array) return null;
        JsonElement? found = null;
        foreach (var parameter in parameters.EnumerateArray())
        {
            if (Text(parameter, "key") != name) continue;
            if (found is not null) throw Invalid("A Dataverse target occurs more than once.");
            found = parameter.GetProperty("value");
        }

        return found is { ValueKind: JsonValueKind.Object } ? found : null;
    }

    private static string Text(JsonElement parent, string name) => parent.GetProperty(name).GetString() is { Length: > 0 } text ? text : throw new FormatException($"{name} is empty.");

    private static Guid Id(JsonElement parent, string name) => parent.GetProperty(name).GetGuid();

    /// <summary>Reads <c>/Date(1700000000000+0000)/</c>. The number is UTC, whatever offset follows.</summary>
    private static DateTimeOffset Date(string text)
    {
        const string start = "/Date(";
        if (!text.StartsWith(start, StringComparison.Ordinal) || !text.EndsWith(")/", StringComparison.Ordinal)) throw new FormatException("OperationCreatedOn is no date.");
        var number = text.AsSpan(start.Length);
        number = number[..Math.Max(number.IndexOfAny("+-)"), 0)];
        return DateTimeOffset.UnixEpoch.AddMilliseconds(long.Parse(number, NumberStyles.None, CultureInfo.InvariantCulture));
    }

    private static PortaqorException Invalid(string reason, Exception? cause = null) => new(ErrorCode.Invalid, reason, cause);
}
