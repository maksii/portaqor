using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Portaqor.Definitions;
using Portaqor.Scry;

namespace Portaqor.Echo;

/// <summary>What waits in the queue of a stream.</summary>
internal abstract class StreamItem;

/// <summary>
/// One event in the form in which pages get it. It is written once, and every stream that gets the event shares the bytes.
/// </summary>
internal sealed class Frame : StreamItem
{
    /// <summary>Bytes of the progress data in the event of a job. Every report goes to every stream that follows the job.</summary>
    private const int LargestProgress = 1024;

    /// <summary>The payload of a job holds its progress data one level deeper than the application wrote it.</summary>
    private static readonly JsonDocumentOptions Payload = new() { MaxDepth = PortaqorJson.Plain.MaxDepth + 1 };

    // Serialization is synchronous. Keep a small cleared buffer per writer thread and copy only the finished frame to the queue.
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _scratch;

    private readonly byte[] _bytes;
    private readonly int _name;
    private readonly int _data;

    private Frame(string? id, string name, ReadOnlySpan<byte> data, EventPosition? position)
    {
        _name = id is null ? 0 : "id: \n"u8.Length + Encoding.UTF8.GetByteCount(id);
        _data = _name + "event: \ndata: "u8.Length + Encoding.UTF8.GetByteCount(name);
        _bytes = new byte[_data + data.Length + 2];
        if (id is not null)
        {
            "id: "u8.CopyTo(_bytes);
            Encoding.UTF8.GetBytes(id, _bytes.AsSpan("id: "u8.Length));
            _bytes[_name - 1] = (byte)'\n';
        }

        "event: "u8.CopyTo(_bytes.AsSpan(_name));
        Encoding.UTF8.GetBytes(name, _bytes.AsSpan(_name + "event: "u8.Length));
        "\ndata: "u8.CopyTo(_bytes.AsSpan(_data - "\ndata: "u8.Length));
        data.CopyTo(_bytes.AsSpan(_data));
        "\n\n"u8.CopyTo(_bytes.AsSpan(_bytes.Length - 2));
        (Id, Name, Position) = (id, name, position);
    }

    /// <summary>A comment, which only shows that the stream is alive.</summary>
    private Frame(string comment) => (Name, _bytes) = ("", Encoding.UTF8.GetBytes($": {comment}\n\n"));

    public static Frame Alive { get; } = new("alive");

    /// <summary>The planned end: the time is over, or the token ends.</summary>
    public static Frame EndOfTime { get; } = End("time");

    public static Frame EndOfPermission { get; } = End("permission");

    public static Frame EndForRestart { get; } = End("restart");

    /// <summary>Events are late. The page asks for its state again and again until the next <c>ready</c>.</summary>
    public static Frame Delayed { get; } = new(null, "reset", """{"reason":"delayed"}"""u8, null);

    public string? Id { get; }

    public string Name { get; }

    public MessageCheck? Check { get; private init; }

    public AudienceRecipients? Recipients { get; private init; }

    /// <summary>Null for what has no place among the events.</summary>
    public EventPosition? Position { get; }

    public ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>For a page that must keep its older position, because it did not get everything up to this event.</summary>
    public ReadOnlySpan<byte> BytesWithoutId => _bytes.AsSpan(_name);

    public ReadOnlySpan<byte> Data => _bytes.AsSpan(_data, _bytes.Length - _data - 2);

    /// <param name="mark">Of the history.</param>
    /// <param name="position">Every later change will arrive.</param>
    /// <param name="refused">Places in the request of the page.</param>
    /// <param name="isPresent">Others see that this page follows a scope, so it should stay connected while its tab is hidden.</param>
    /// <param name="page">The name of the page when it sets details of its contact.</param>
    /// <param name="hasShownJobs">The lists of the jobs that its scopes show follow. Without this mark the page forgets those that it has.</param>
    public static Frame Ready(string mark, EventPosition position, IReadOnlyList<int> refused, bool isPresent = false, Guid? page = null, bool hasShownJobs = false) =>
        new(position.ToText(mark), "ready",
            Encoding.UTF8.GetBytes($$"""{"refused":[{{string.Join(',', refused)}}]{{(isPresent ? ",\"present\":true" : "")}}{{(page is { } id ? $",\"page\":\"{id:D}\"" : "")}}{{(hasShownJobs ? ",\"shown\":true" : "")}}}"""), position);

    /// <summary>
    /// All unfinished jobs that the page may see on these topics, one entry for each topic, also for one without jobs. It has no position: what happened before the page
    /// followed the topics is in it, and every later change is an event.
    /// </summary>
    public static Frame Lists(IReadOnlyCollection<string> topics, ILookup<string, Traverse.ShownJob> jobs)
    {
        var data = TakeBuffer();
        using (var json = new Utf8JsonWriter(data))
        {
            json.WriteStartObject();
            json.WritePropertyName("lists");
            WriteLists(json, topics, jobs);
            json.WriteEndObject();
        }

        var frame = new Frame(null, EventKinds.Shown, data.WrittenSpan, null);
        ReturnBuffer(data);
        return frame;
    }

    public static void WriteLists(Utf8JsonWriter json, IReadOnlyCollection<string> topics, ILookup<string, Traverse.ShownJob> jobs)
    {
        Span<Range> ranges = stackalloc Range[6];
        json.WriteStartArray();
        foreach (var topic in topics)
        {
            var fields = ranges[..topic.AsSpan().Split(ranges, '/')];
            json.WriteStartObject();
            WriteScope(json, topic, fields);
            json.WriteString("type", topic.AsSpan(fields[5]));
            json.WriteStartArray("jobs");
            var withStarter = IsWithStarter(topic, fields);
            foreach (var job in jobs[topic])
            {
                json.WriteStartObject();
                WriteShown(json, job.Id, job.State, job.Revision, job.Percent, withStarter ? job.StartedBy : null);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        json.WriteEndArray();
    }


    /// <summary>The page missed something that it cannot get any more. It reads its state again and goes on from here.</summary>
    public static Frame Lost(string mark, EventPosition position) => new(position.ToText(mark), "reset", """{"reason":"position"}"""u8, position);

    /// <summary>
    /// Null for a kind that this version does not know, and for a row that cannot be written. One bad row must not stop the events of everybody.
    /// </summary>
    public static Frame? Of(StoredEvent stored, string mark, ILogger logger, IRedactor redactor)
    {
        try
        {
            var data = TakeBuffer();
            using (var json = new Utf8JsonWriter(data))
            {
                json.WriteStartObject();
                if (!Write(json, stored)) return null;
                json.WriteEndObject();
            }

            var name = stored.Kind switch
            {
                EventKinds.PrivateState => EventKinds.State,
                EventKinds.Others or EventKinds.Self or EventKinds.Audience => EventKinds.Message,
                _ => stored.Kind,
            };
            var frame = new Frame(stored.Position.ToText(mark), name, data.WrittenSpan, stored.Position) { Recipients = stored.Audience?.Recipients, Check = stored.Check };
            ReturnBuffer(data);
            return frame;
        }
        catch (Exception exception)
        {
            // environment/site/kind/key
            var topic = stored.Topic.Split('/');
            EchoLog.BadEvent(
                logger, stored.Kind, stored.Position.Number, topic[0], topic.Length > 1 ? topic[1] : "-",
                topic is [_, _, "contact", var contact] ? $"contact:{contact}" : "-", redactor.Describe(exception));
            return null;
        }
    }

    private static ArrayBufferWriter<byte> TakeBuffer()
    {
        var buffer = _scratch;
        _scratch = null;
        return buffer ?? new ArrayBufferWriter<byte>(256);
    }

    private static void ReturnBuffer(ArrayBufferWriter<byte> buffer)
    {
        if (buffer.Capacity > 16 * 1024) return;
        buffer.Clear();
        _scratch = buffer;
    }

    /// <summary>Only the fields that are documented. A topic has the form <c>environment/site/kind/key</c>, see <see cref="Topics"/>.</summary>
    private static bool Write(Utf8JsonWriter json, StoredEvent stored)
    {
        // Keep the fields as spans into the address. The last range takes any extra fields in a malformed row.
        var topic = stored.Topic.AsSpan();
        Span<Range> ranges = stackalloc Range[6];
        var fields = ranges[..topic.Split(ranges, '/')];
        switch (stored.Kind)
        {
            case EventKinds.Notice:
                // A wake-up only. The client must claim the message with current authorization.
                return stored.Subject switch
                {
                    EventKinds.Notice => true,
                    EventKinds.Self or EventKinds.Others => stored.ContactId is { } sender && sender != Guid.Empty,
                    EventKinds.Audience => stored.Audience is not null,
                    _ => false,
                };
            case EventKinds.Job:
                json.WriteString("id", topic[fields[3]]);
                using (var payload = JsonDocument.Parse(stored.Payload, Payload))
                {
                    Copy(json, payload.RootElement, "state");
                    json.WriteNumber("version", stored.Revision!.Value);
                    Copy(json, payload.RootElement, "percent");
                    Copy(json, payload.RootElement, "step");
                    WriteProgress(json, payload.RootElement, stored.ProgressPolicy);
                }

                return true;
            case EventKinds.Shown:
                return WriteShownChange(json, stored, topic, fields);
            case EventKinds.Changed:
            case EventKinds.Presence:
                WriteScope(json, topic, fields);
                return true;
            case EventKinds.PrivateState:
                if (stored.Audience is null || fields.Length != 5 || !topic[fields[2]].SequenceEqual("audience")) return false;
                goto case EventKinds.State;
            case EventKinds.State:
                json.WriteString("name", stored.Subject);
                WriteScope(json, topic, fields);
                return true;
            case EventKinds.Audience:
                return WriteAudience(json, stored, topic, fields);
            case EventKinds.Self:
            case EventKinds.Others:
            case EventKinds.Message:
                json.WriteString("type", stored.Subject);
                if (topic[fields[2]].SequenceEqual("scope")) WriteScope(json, topic, fields);
                json.WritePropertyName("data");
                json.WriteRawValue(stored.Payload, skipInputValidation: true);
                return true;
            default:
                return false;
        }
    }

    private static bool WriteShownChange(Utf8JsonWriter json, StoredEvent stored, ReadOnlySpan<char> topic, ReadOnlySpan<Range> fields)
    {
        if (fields.Length != 6) return false;
        WriteScope(json, topic, fields);
        json.WriteString("type", topic[fields[5]]);
        json.WriteStartObject("job");
        using (var payload = JsonDocument.Parse(stored.Payload, Payload))
        {
            var percent = payload.RootElement.TryGetProperty("percent", out var value) && value.ValueKind is JsonValueKind.Number ? value.GetInt16() : (short?)null;
            WriteShown(json, Guid.Parse(stored.Subject!), payload.RootElement.GetProperty("state").GetString()!, stored.Revision!.Value, percent,
                IsWithStarter(topic, fields) ? stored.ContactId : null);
        }

        json.WriteEndObject();
        return true;
    }

    private static bool WriteAudience(Utf8JsonWriter json, StoredEvent stored, ReadOnlySpan<char> topic, ReadOnlySpan<Range> fields)
    {
        if (stored.Audience is not { } audience || !topic[fields[2]].SequenceEqual("audience") || fields.Length is not (3 or 5)) return false;
        json.WriteString("type", stored.Subject);
        if (fields.Length == 5) WriteScope(json, topic, fields);
        json.WritePropertyName("data");
        json.WriteRawValue(JsonMarshal.GetRawUtf8Value(audience.Data), skipInputValidation: true);
        return true;
    }

    private static void WriteScope(Utf8JsonWriter json, ReadOnlySpan<char> topic, ReadOnlySpan<Range> fields)
    {
        json.WriteString("scope", topic[fields[3]]);
        json.WriteString("key", topic[fields[4]]);
    }

    private static bool IsWithStarter(ReadOnlySpan<char> topic, ReadOnlySpan<Range> fields) => topic[fields[2]].SequenceEqual(Topics.ShownWithStarter);

    private static void WriteShown(Utf8JsonWriter json, Guid id, string state, long revision, short? percent, Guid? startedBy)
    {
        json.WriteString("id", id);
        json.WriteString("state", state);
        json.WriteNumber("version", revision);
        if (percent is { } done) json.WriteNumber("percent", done);
        if (startedBy is { } contact) json.WriteString("startedBy", contact);
    }

    /// <summary>The progress data, or a mark that the job has more than an event takes. Without both there is none, and the page forgets what it had.</summary>
    private static void WriteProgress(Utf8JsonWriter json, JsonElement job, Registrations? policy)
    {
        var isOmitted = job.TryGetProperty("dataOmitted", out var mark) && mark.ValueKind is JsonValueKind.True;
        var limited = job.TryGetProperty("progressBytes", out var bytes);
        if (!isOmitted && job.TryGetProperty(limited ? "limitedData" : "data", out var data) && data.ValueKind is not JsonValueKind.Null)
        {
            var limit = ProgressLimit(job, bytes, policy);
            Span<byte> compact = stackalloc byte[LargestProgress];
            var length = WithoutSpaces(JsonMarshal.GetRawUtf8Value(data), compact[..limit]);
            isOmitted = length > limit;
            if (!isOmitted)
            {
                json.WritePropertyName("data");
                json.WriteRawValue(compact[..length], skipInputValidation: true);
            }
        }

        if (isOmitted) json.WriteBoolean("dataOmitted", true);
        if (!job.TryGetProperty("cancelClosed", out var closed) || closed.ValueKind is not JsonValueKind.True) return;
        // The only right that is the same for everybody. The page keeps the others from its last read.
        json.WriteStartObject("can");
        json.WriteBoolean("cancel", false);
        json.WriteEndObject();
    }

    private static int ProgressLimit(JsonElement job, JsonElement bytes, Registrations? policy)
    {
        // Keep the tighter limit across deployments. Older events have no job type, so a restricted host omits their data.
        var limit = bytes.ValueKind != JsonValueKind.Undefined ? Math.Clamp(bytes.GetInt32(), 0, LargestProgress) : LargestProgress;
        if (policy is not null)
        {
            var current = job.TryGetProperty("jobType", out var type) && type.GetString() is { } name ? policy.Jobs.GetValueOrDefault(name) : null;
            limit = Math.Min(limit, current?.LiveProgressBytes ?? 0);
        }

        return limit;
    }

    /// <summary>PostgreSQL writes a space after each colon and comma. The limit counts the JSON as the application knows it.</summary>
    private static int WithoutSpaces(ReadOnlySpan<byte> json, Span<byte> kept)
    {
        var (length, inString, escaped) = (0, false, false);
        foreach (var b in json)
        {
            if (escaped) escaped = false;
            else if (b == '\\') escaped = true;
            else if (b == '"') inString = !inString;
            else if (!inString && b is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t') continue;
            if (length == kept.Length) return length + 1;
            kept[length++] = b;
        }

        return length;
    }

    private static void Copy(Utf8JsonWriter json, JsonElement from, string name)
    {
        if (!from.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null) return;
        json.WritePropertyName(name);
        value.WriteTo(json);
    }

    private static Frame End(string reason) => new(null, "end", Encoding.UTF8.GetBytes($$"""{"reason":"{{reason}}"}"""), null);
}

/// <summary>
/// The stream may deliver these topics from now on, so what it missed on them comes first. It stands in the queue at the place where their live
/// events begin.
/// </summary>
internal sealed class CatchUp : StreamItem
{
    /// <summary>Of the history in which the positions count.</summary>
    public required string Mark { get; init; }

    /// <summary>Empty when only <see cref="Safe"/> changes or only <see cref="Lists"/> are read.</summary>
    public required string[] Topics { get; init; }

    /// <summary>Topics of shown jobs whose list the page needs, after the events that it missed.</summary>
    public string[] Lists { get; init; } = [];

    /// <summary>One position per address for holds that began at different times. Empty if all start at From.</summary>
    public EventPosition[] Starts { get; init; } = [];

    public string[] Roles { get; init; } = [];

    public required EventPosition From { get; init; }

    public required EventPosition To { get; init; }

    /// <summary>
    /// The page has everything only up to here, because other topics are still held. Later events are sent without a position, so a page that
    /// loses the connection gets them again and misses none. Null: nothing is held.
    /// </summary>
    public required EventPosition? Safe { get; init; }

    /// <summary>The first one of a stream, which continues at the position of the page.</summary>
    public required bool IsFirst { get; init; }
}
