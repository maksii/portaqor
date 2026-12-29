using Portaqor.Definitions;

namespace Portaqor;

/// <summary>Limits and visibility of one state registration.</summary>
public sealed record StateOptions
{
    // Null distinguishes a registration default from a conflicting explicit setting.
    private readonly bool? _allowRoleAudience;
    private readonly bool? _announceChanges;
    private readonly int? _maxKept;

    /// <summary>Lifetime of an entry after a write. One second to one day.</summary>
    public TimeSpan ExpiresAfter { get; init; } = TimeSpan.FromDays(1);

    /// <summary>False keeps the values in an unlogged table that loses its rows after a database failure.</summary>
    public bool Durable { get; init; } = true;

    /// <summary>Also end each entry when its author or an addressed contact leaves the key. Requires site-local presence.</summary>
    public bool EndsWithPresence { get; init; }

    /// <summary>Require an explicit audience for every new or replacement entry. Unaddressed claims and additions are refused.</summary>
    public bool RequireAudience { get; init; }

    /// <summary>Allow web roles in an audience. Defaults to true except with EndsWithPresence or SharedWith, which forbid it.</summary>
    public bool AllowRoleAudience
    {
        get => _allowRoleAudience ?? !EndsWithPresence;
        init => _allowRoleAudience = value;
    }

    /// <summary>When a contact sets an addressed value, include that contact in the audience as well.</summary>
    public bool IncludeAuthor { get; init; }

    /// <summary>Send change and expiry hints. Defaults to true for scoped state. Server-only state requires false.</summary>
    public bool AnnounceChanges
    {
        get => _announceChanges ?? true;
        init => _announceChanges = value;
    }

    /// <summary>Include the value type of this announced state in the generated TypeScript contract. Defaults to false.
    /// This describes a type only. Changes still carry just the name, scope and key. Server-only states are never exported.</summary>
    public bool ExportValueType { get; init; }

    /// <summary>Maximum UTF-8 bytes of one JSON value, from 1 to 65,536.</summary>
    public int MaxValueBytes { get; init; } = 65_536;

    /// <summary>Largest list size a handler may ask to keep, from 1 to 100. Omit when RequireAudience forbids appending.</summary>
    public int MaxKept
    {
        get => _maxKept ?? 100;
        init => _maxKept = value;
    }

    internal bool HasListLimit => _maxKept.HasValue;

    internal StateOptions ForScope(bool serverOnly, bool shared) => this with
    {
        AllowRoleAudience = _allowRoleAudience ?? (!EndsWithPresence && !shared),
        AnnounceChanges = _announceChanges ?? !serverOnly,
    };
}

/// <summary>Options for one write. Later writes renew the entry with their own lifetime.</summary>
/// <param name="ExpiresAfter">One second up to the registered lifetime.</param>
/// <param name="Audience">Who may read this entry in addition to system calls.</param>
public readonly record struct StateWriteOptions(TimeSpan ExpiresAfter, LiveAudience? Audience = null);

/// <summary>Options of a shared state.</summary>
public sealed class StateBuilder
{
    private readonly StateDraft _draft;

    internal StateBuilder(StateDraft draft) => _draft = draft;

    /// <summary>End each entry when its author or any individually addressed contact leaves the key. Requires site-local presence.</summary>
    public StateBuilder EndsWithPresence()
    {
        _draft.Options = _draft.Options with { EndsWithPresence = true };
        return this;
    }
}
