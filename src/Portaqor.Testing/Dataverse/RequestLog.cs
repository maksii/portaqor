using System.Net;

namespace Portaqor.Testing;

/// <summary>One request that reached the server, or one part of a batch.</summary>
public sealed class DataverseRequest
{
    // Most tests only inspect the log after the response. Allocate a promise only for a waiter.
    private static readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _finished;

    static DataverseRequest() => Done.SetResult();

    /// <summary>Takes ownership of the case-insensitive headers from the server or batch reader.</summary>
    internal DataverseRequest(string method, string address, Dictionary<string, string> headers, string body)
    {
        Method = method;
        Address = address;
        if (!headers.Comparer.Equals(StringComparer.OrdinalIgnoreCase)) headers = new(headers, StringComparer.OrdinalIgnoreCase);
        headers.Remove("Authorization");
        Headers = headers;
        Body = body;
    }

    /// <summary>Position in the log, from 1.</summary>
    public int Number { get; internal set; }

    /// <summary>When it arrived, on the monotonic clock.</summary>
    public long ArrivedAt { get; } = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>HTTP method.</summary>
    public string Method { get; }

    /// <summary>Address below <c>/api/data/v9.2/</c> with the query, still encoded.</summary>
    public string Address { get; }

    /// <summary>Decoded address. FetchXML is readable here.</summary>
    public string DecodedAddress => WebUtility.UrlDecode(Address);

    /// <summary>Headers without the bearer token.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>The body as text.</summary>
    public string Body { get; }

    /// <summary>Logical name of the table, or the name of the function, action or <c>$batch</c>.</summary>
    public string Table { get; internal set; } = "";

    /// <summary>Name of the application that signed in, or empty.</summary>
    public string Caller { get; internal set; } = "";

    /// <summary>ID of the user the request really ran as.</summary>
    public Guid ActingUser { get; internal set; }

    /// <summary>Status of the answer; 0 while the request runs or when the connection was dropped.</summary>
    public int Status { get; internal set; }

    /// <summary>True when the client closed the connection before the answer.</summary>
    public bool Aborted { get; internal set; }

    /// <summary>Parts of a batch, in order. Empty for other requests.</summary>
    public IReadOnlyList<DataverseRequest> Parts => PartList;

    /// <summary>Completes when the server is done with the request, in any way.</summary>
    public Task Finished
    {
        get
        {
            if (Volatile.Read(ref _finished) is { } current) return current.Task;
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return (Interlocked.CompareExchange(ref _finished, waiting, null) ?? waiting).Task;
        }
    }

    internal DataverseRequest[] PartList { get; set; } = [];

    internal void Finish()
    {
        foreach (var part in PartList) part.Finish();
        Interlocked.CompareExchange(ref _finished, Done, null)?.TrySetResult();
    }

    /// <inheritdoc />
    public override string ToString() => $"{Number}. {Method} {DecodedAddress} by {Caller} as {ActingUser}: {Status}";
}

/// <summary>All requests to a server, for tests such as "at most one request". Safe to read while requests run.</summary>
public sealed class RequestLog
{
    private readonly Lock _gate = new();
    private readonly List<DataverseRequest> _requests = [];
    private int _number;

    /// <summary>HTTP requests so far. A batch counts once.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _requests.Count;
        }
    }

    /// <summary>A copy of the log, oldest first.</summary>
    public IReadOnlyList<DataverseRequest> All
    {
        get
        {
            lock (_gate) return [.. _requests];
        }
    }

    /// <summary>All operations: direct requests, and the parts of a batch instead of the batch.</summary>
    public IReadOnlyList<DataverseRequest> Operations => SelectOperations(null);

    /// <summary>Operations on one table.</summary>
    public IReadOnlyList<DataverseRequest> For(string table) => SelectOperations(request => request.Table == table);

    /// <summary>Operations that change something.</summary>
    public IReadOnlyList<DataverseRequest> Writes => SelectOperations(request => request.Method != "GET");

    private List<DataverseRequest> SelectOperations(Func<DataverseRequest, bool>? include)
    {
        lock (_gate)
        {
            var result = new List<DataverseRequest>(include is null ? _requests.Count : 0);
            foreach (var request in _requests)
            {
                if (request.Table == "$batch")
                {
                    foreach (var part in request.PartList)
                        if (include is null || include(part)) result.Add(part);
                }
                else if (include is null || include(request)) result.Add(request);
            }

            return result;
        }
    }

    /// <summary>Returns the log and forgets it in one step, so that a long run does not keep every request.</summary>
    public IReadOnlyList<DataverseRequest> Take()
    {
        lock (_gate)
        {
            DataverseRequest[] taken = [.. _requests];
            _requests.Clear();
            return taken;
        }
    }

    /// <summary>Forgets everything, usually after the setup of a test.</summary>
    public void Clear()
    {
        lock (_gate) _requests.Clear();
    }

    /// <summary>Counts the requests that arrive while an action runs.</summary>
    public async Task<int> CountDuringAsync(Func<Task> action)
    {
        var before = Volatile.Read(ref _number);
        await action();
        return Volatile.Read(ref _number) - before;
    }

    internal void Add(DataverseRequest request)
    {
        lock (_gate)
        {
            request.Number = ++_number;
            _requests.Add(request);
        }
    }
}
