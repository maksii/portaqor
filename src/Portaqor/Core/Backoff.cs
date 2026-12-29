namespace Portaqor;

/// <summary>Pauses between questions to another system: each is twice as long as the one before, up to a longest one.</summary>
public sealed record Backoff
{
    private Backoff(TimeSpan first, TimeSpan longest) => (First, Longest) = (first, longest);

    /// <summary>The first pause.</summary>
    public TimeSpan First { get; }

    /// <summary>No pause is longer.</summary>
    public TimeSpan Longest { get; }

    /// <summary>Starts with a short pause and doubles it.</summary>
    /// <param name="first">The first pause, at least 100 milliseconds.</param>
    /// <param name="max">The longest pause.</param>
    public static Backoff From(TimeSpan first, TimeSpan max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(first, TimeSpan.FromMilliseconds(100));
        ArgumentOutOfRangeException.ThrowIfLessThan(max, first);
        return new Backoff(first, max);
    }

    /// <summary>The same pause each time.</summary>
    /// <param name="pause">The pause, at least 100 milliseconds.</param>
    public static Backoff Every(TimeSpan pause) => From(pause, pause);

    /// <summary>
    /// The pause that belongs to the time since the first question. It needs no count of questions, so a restart changes nothing.
    /// </summary>
    internal TimeSpan After(TimeSpan passed)
    {
        var pause = First;
        for (var end = pause; end <= passed && pause < Longest; end += pause) pause = pause * 2 < Longest ? pause * 2 : Longest;
        return pause;
    }

    /// <summary>
    /// The pause before the next question, not longer than the time that is left. In whole milliseconds and rounded up, because a timer drops the
    /// rest: a pause of less than one would be none, and the questions would follow each other without a break.
    /// </summary>
    internal TimeSpan After(TimeSpan passed, TimeSpan left)
    {
        var pause = After(passed);
        if (pause > left) pause = left;
        return pause > TimeSpan.Zero ? TimeSpan.FromMilliseconds(Math.Ceiling(pause.TotalMilliseconds)) : TimeSpan.Zero;
    }
}
