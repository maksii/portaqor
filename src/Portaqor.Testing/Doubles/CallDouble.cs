namespace Portaqor.Testing;

/// <summary>
/// Who calls, and what the handler gets beside its input. The rules of the registration are not asked, so every caller passes. Test rules with
/// <see cref="PortaqorTestHost"/>.
/// </summary>
public sealed record CallDouble
{
    /// <summary>Default: a contact with a new ID.</summary>
    public Originator Originator { get; init; } = new(OriginatorKind.Contact, Guid.NewGuid());

    /// <summary>The web roles that the handler finds in <c>Authorization</c>.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>What the registration takes from the request of the page.</summary>
    public IReadOnlyDictionary<string, string> Information { get; init; } = new Dictionary<string, string>();

    /// <summary>For a handler that was registered with <c>OnRecord</c>, for example a <see cref="RecordDouble"/>.</summary>
    public IRecord? Record { get; init; }

    /// <summary>For a handler that was registered with <c>OnList</c>.</summary>
    public IRecordList? List { get; init; }

    /// <summary>For a handler that creates rows.</summary>
    public INewRecords? NewRecords { get; init; }

    /// <summary>What <c>AsApplication</c> returns.</summary>
    public IDataverse? Application { get; init; }

    /// <summary>For a registration with <c>AcceptsFile</c>.</summary>
    public PageFile? File { get; init; }
}

/// <summary>To whom a handler sent something.</summary>
public enum SentTo
{
    /// <summary>Everybody who follows the scope.</summary>
    Scope,

    /// <summary>The same, without the sender.</summary>
    Others,

    /// <summary>Only the pages of the sender that follow the scope.</summary>
    Self,

    /// <summary>The roles and contacts of an audience.</summary>
    Audience,

    /// <summary>One contact.</summary>
    Contact,

    /// <summary>Everybody on the site.</summary>
    Everybody,

    /// <summary>A broadcast for signed-in contacts only.</summary>
    SignedIn,
}

/// <summary>A live message of a handler.</summary>
/// <param name="To">Who gets it.</param>
/// <param name="Name">The registered name of the message, or <c>changed</c> for a hint without data.</param>
/// <param name="Message">The message. Null for <c>changed</c>.</param>
public sealed record SentMessage(SentTo To, string Name, object? Message)
{
    /// <summary>False for messages registered with WithoutReplay.</summary>
    public bool Replay { get; init; } = true;

    /// <summary>The scope, when it was sent to one.</summary>
    public string? Scope { get; init; }

    /// <summary>The key of the scope.</summary>
    public string? Key { get; init; }

    /// <summary>For <see cref="SentTo.Contact"/>.</summary>
    public Guid? ContactId { get; init; }

    /// <summary>For <see cref="SentTo.Audience"/>.</summary>
    public LiveAudience? Audience { get; init; }
}
