namespace Portaqor.Performance.Endurance;

/// <summary>What the host, the ledger and the runner of the endurance scenario agree on. The secrets are invented and exist only in the lab.</summary>
internal static class Protocol
{
    /// <summary>The network name of the ledger, which is also the outside service and the receiver of the webhooks.</summary>
    public const string Ledger = "ledger";

    public const int LedgerPort = 8090;

    /// <summary>The table that the catch-up reads. The ledger adds and deletes its rows.</summary>
    public const string ChangeTable = "perf_change";

    public const string CallerSecret = "whsec_cGVyZi1jYWxsZXItc2VjcmV0LWludmVudGVkLTAwMDE=";

    public const string ReceiverSecret = "whsec_cGVyZi1yZWNlaXZlci1zZWNyZXQtaW52ZW50ZWQtMDAx";

    /// <summary>A job of this marker prefix waits before its first effect, so that the runner can delete it on purpose.</summary>
    public const string LosePrefix = "lose-";
}

/// <summary>The body of the outgoing webhook that ends every piece of work. It is stored together with the last step.</summary>
internal sealed record PerfDone(string Marker, string Kind, Guid Job);

internal sealed record EffectCall(string Marker, string Kind, Guid Job);

internal sealed record ChangeReport(IReadOnlyList<string> Changed, IReadOnlyList<Guid> Deleted);

internal sealed record EndureJobInput(string Marker, Guid ItemId, int WaitSeconds = 0);

internal sealed record UploadInput(string Marker, string Sha256);

internal sealed record PaidEvent(string Marker);

internal sealed record TickInput;

internal sealed record CreateInput(string Marker);

internal sealed record CreatedRow(Guid Id);

internal sealed record PublicQuestion(string Reference);

internal sealed record MarkedNotify(Guid ItemId, string Marker);

/// <summary>The message to a stream: the marker lets the ledger know what arrived.</summary>
internal sealed record Marked(string Marker);
