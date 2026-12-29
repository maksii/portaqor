namespace Portaqor;

/// <summary>What a page receives about a failure. The HTTP status, code, reference and retry instructions remain available.</summary>
public enum FailureDisclosure
{
    /// <summary>Include the usual bounded reason, details, validation fields and job messages and item failures.</summary>
    Full,
    /// <summary>Include a machine-readable reason, without details, messages or field and item failures.</summary>
    ReasonOnly,
    /// <summary>Omit the reason as well.</summary>
    CodeOnly,
}

/// <summary>Extra requirements on uploads of one registration. No option bypasses a host scanner or increases its time limit.</summary>
public sealed record FileInspection
{
    /// <summary>Do not start this host without an <see cref="IFileScanner"/> when this registration accepts uploads.</summary>
    public bool RequireScanner { get; init; }

    /// <summary>Time for the scanner, from one second to one hour, capped by <c>Files:Scan</c>.</summary>
    public TimeSpan? ScanTimeout { get; init; }

    /// <summary>Time for the registration's <see cref="IFileCheck"/>, from one second to one hour, capped by <c>Files:Scan</c>.</summary>
    public TimeSpan? CheckTimeout { get; init; }

    /// <summary>Use a fixed validation message instead of the check's explanation.</summary>
    public bool HideCheckMessage { get; init; }
}
