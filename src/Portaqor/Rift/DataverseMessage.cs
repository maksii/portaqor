using System.Globalization;
using System.Text.Json;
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
internal sealed record DataverseMessage(Guid OrganizationId, string EventId, DataverseChange Change, int Depth, Guid InitiatingUserId)
{
    // The contexts of plug-ins that called each other stand inside each other.
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 256, AllowDuplicateProperties = false };

    /// <summary>
    /// A change made directly by Portaqor. A change that a plug-in made because of it is another one and arrives. So does a change that cannot be
    /// proved to be an own one: a handler must tolerate an extra event, and could not know of a missing one.
    /// </summary>
    public bool IsOwn(ApplicationIdentity own) => Depth == 1 && (InitiatingUserId == own.PagesUserId || InitiatingUserId == own.JobsUserId);

    /// <summary>Throws <see cref="ErrorCode.Invalid"/>.</summary>
    public static DataverseMessage Read(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, Options);
            return Read(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            throw Invalid("The body is not that of a Dataverse webhook.", exception);
        }
    }

    private static DataverseMessage Read(JsonElement root)
    {
        var message = Text(root, "MessageName");
        var (organization, step) = (Id(root, "OrganizationId"), Id(root.GetProperty("OwningExtension"), "Id"));
        // Above 256 KB Dataverse leaves out the parameters. The row is still named.
        var target = Parameter(root, "Target");
        var row = new RowReference(Text(root, "PrimaryEntityName"), Id(root, "PrimaryEntityId"));
        // A link has no primary row, only the one that it starts from.
        if (row.Id == Guid.Empty && target is { } from) row = new RowReference(Text(from, "LogicalName"), Id(from, "Id"));
        if (row.Id == Guid.Empty) throw Invalid($"The event names no row. Register webhooks for single messages, not for {message}Multiple.");
        // Only an asynchronous step has a system job. A synchronous one has at least its request.
        var operation = Id(root, "OperationId") is var job && job != Guid.Empty ? job
            : root.TryGetProperty("RequestId", out var request) && request.ValueKind is JsonValueKind.String ? request.GetGuid() : Guid.Empty;
        if (operation == Guid.Empty) throw Invalid("The event names neither its system job nor its request.");
        var columns = target is { } changed && changed.TryGetProperty("Attributes", out var attributes) ? attributes.EnumerateArray().ToList() : [];
        return new DataverseMessage(
            organization,
            $"{organization:D}|{operation:D}|{step:D}|{message}|{row.Id:D}",
            new DataverseChange(message, row, [.. columns.Select(column => Text(column, "key"))], Date(Text(root, "OperationCreatedOn"))),
            root.GetProperty(nameof(Depth)).GetInt32(),
            Id(root, "InitiatingUserId"));
    }

    private static JsonElement? Parameter(JsonElement root, string name)
    {
        if (!root.TryGetProperty("InputParameters", out var parameters) || parameters.ValueKind is not JsonValueKind.Array) return null;
        foreach (var parameter in parameters.EnumerateArray())
        {
            if (Text(parameter, "key") == name && parameter.GetProperty("value") is { ValueKind: JsonValueKind.Object } value) return value;
        }

        return null;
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
