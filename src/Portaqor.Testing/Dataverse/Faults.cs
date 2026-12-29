using System.Globalization;

namespace Portaqor.Testing;

/// <summary>One way in which a request can fail. Create it with the static members.</summary>
public sealed class Fault
{
    private Fault() { }

    internal Func<CancellationToken, Task>? Before { get; private init; }
    internal ApiResponse? Answer { get; private init; }
    internal bool Drop { get; private init; }
    internal bool DropAfter { get; private init; }
    internal Func<string, string>? Body { get; private init; }
    internal Func<List<string>, List<string>>? Parts { get; private init; }

    /// <summary>The answer comes later. The work is done after the wait.</summary>
    public static Fault Delay(TimeSpan time) => new() { Before = ct => Task.Delay(time, ct) };

    /// <summary>The request waits until the task completes. Use it to put two requests into a certain order.</summary>
    public static Fault Until(Task task) => new() { Before = task.WaitAsync };

    /// <summary>429 without doing the work.</summary>
    /// <param name="retryAfter">Waiting time in the header <c>Retry-After</c>; null leaves the header out.</param>
    /// <param name="asDate">Writes the waiting time as a date.</param>
    public static Fault Throttled(TimeSpan? retryAfter = null, bool asDate = false) => Error(429, "0x80072322",
        "Number of requests exceeded the limit of 6000 over time window of 300 seconds.", retryAfter, asDate);

    /// <summary>503 without doing the work.</summary>
    public static Fault Unavailable(TimeSpan? retryAfter = null, bool asDate = false) => Error(503, "0x80044151", "The service is temporarily unavailable.", retryAfter, asDate);

    /// <summary>412: somebody else changed the row in between.</summary>
    public static Fault VersionConflict() => Error(412, "0x80060882", "The version of the existing record doesn't match the RowVersion property provided.", null, false);

    /// <summary>Any status with a Dataverse error code. The work is not done.</summary>
    public static Fault Error(int status, string code, string message, TimeSpan? retryAfter = null, bool asDate = false)
    {
        var answer = ApiResponse.Error(new DataverseError(status, code, message));
        if (retryAfter is { } wait)
            answer.Headers["Retry-After"] = asDate ? DateTimeOffset.UtcNow.Add(wait).ToString("R", CultureInfo.InvariantCulture)
                : Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return new Fault { Answer = answer };
    }

    /// <summary>Any answer, for example an HTML page of a gateway. The work is not done.</summary>
    public static Fault Raw(int status, string body, string contentType = "text/html") => new() { Answer = new ApiResponse(status, body, contentType) };

    /// <summary>The connection ends before the work is done.</summary>
    public static Fault DropBefore() => new() { Drop = true };

    /// <summary>The work is done, then the connection ends without an answer.</summary>
    public static Fault DropAfterwards() => new() { DropAfter = true };

    /// <summary>The work is done, but the answer is cut in the middle of the JSON.</summary>
    public static Fault BrokenJson() => new() { Body = text => text[..(text.Length / 2)] };

    /// <summary>The work is done, but the answer is changed.</summary>
    public static Fault ChangedBody(Func<string, string> change) => new() { Body = change };

    /// <summary>A batch answers only its first parts.</summary>
    public static Fault PartialBatch(int parts) => new() { Parts = all => [.. all.Take(parts)] };

    /// <summary>A batch answers its parts in the reverse order.</summary>
    public static Fault SwappedBatchParts() => new() { Parts = all => [.. Enumerable.Reverse(all)] };
}

/// <summary>Failures that a server will produce. The first rule that fits a request is used.</summary>
public sealed class FaultPlan
{
    private readonly Lock _gate = new();
    private readonly List<Rule> _rules = [];

    private sealed class Rule(Fault fault, Func<DataverseRequest, bool> when, int left)
    {
        public Fault Fault { get; } = fault;
        public Func<DataverseRequest, bool> When { get; } = when;
        public int Left { get; set; } = left;
    }

    /// <summary>Lets the next request fail.</summary>
    public FaultPlan Next(Fault fault) => Add(fault, _ => true, 1);

    /// <summary>Lets requests fail.</summary>
    /// <param name="fault">How.</param>
    /// <param name="when">Which requests. A batch is one request; look into its parts to find a table.</param>
    /// <param name="times">How many of them. Default: all, until <see cref="Clear"/>.</param>
    public FaultPlan Add(Fault fault, Func<DataverseRequest, bool> when, int times = int.MaxValue)
    {
        lock (_gate) _rules.Add(new Rule(fault, when, times));
        return this;
    }

    /// <summary>Lets requests fail that touch a table, directly or inside a batch.</summary>
    public FaultPlan On(string table, Fault fault, int times = int.MaxValue) =>
        Add(fault, r => r.Table == table || r.Parts.Any(p => p.Table == table), times);

    /// <summary>Ends all failures.</summary>
    public void Clear()
    {
        lock (_gate) _rules.Clear();
    }

    internal Fault? Take(DataverseRequest request)
    {
        lock (_gate)
        {
            var rule = _rules.Find(r => r.When(request));
            if (rule is not null && --rule.Left == 0) _rules.Remove(rule);
            return rule?.Fault;
        }
    }
}
