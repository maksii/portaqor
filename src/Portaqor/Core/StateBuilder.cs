using Portaqor.Definitions;

namespace Portaqor;

/// <summary>Options of a shared state.</summary>
public sealed class StateBuilder
{
    private readonly StateDraft _draft;

    internal StateBuilder(StateDraft draft) => _draft = draft;

    /// <summary>End each entry when its author or any individually addressed contact leaves the key. Requires site-local presence.</summary>
    public StateBuilder EndsWithPresence()
    {
        _draft.EndsWithPresence = true;
        return this;
    }
}
