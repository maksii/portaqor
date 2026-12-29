namespace Portaqor.Storage;

/// <summary>
/// The doorbell between instances: PostgreSQL notifications as hints. A hint can be lost, repeated or late, so every receiver also
/// asks the database now and then. Singleton, safe for concurrent use.
/// </summary>
internal interface IChangeSignal
{
    /// <summary>
    /// Wakes this instance at once and the others within about 20 ms. Never blocks and never throws; without a database the hint is
    /// dropped. Called by <see cref="UnitOfWork"/> after a commit. Call it directly only for something that is already stored, or
    /// that needs no storing.
    /// </summary>
    void Ring(string hint);

    /// <summary>
    /// Calls <paramref name="receive"/> with the text after the prefix for every hint that starts with <paramref name="prefix"/>.
    /// The handler runs on the thread of the listener: it must return at once and must not throw.
    /// </summary>
    /// <param name="prefix">One of <see cref="Hints"/>.</param>
    /// <param name="receive">Receives the rest of the hint, empty for a plain one.</param>
    /// <param name="connected">
    /// Called after every connect of the listener, also the first. Hints from before are lost, so whoever caches something throws it
    /// away here.
    /// </param>
    /// <returns>Dispose it to stop. A call that is already running can still finish.</returns>
    IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null);
}

/// <summary>All hints. Variable parts follow the prefix and contain only names, IDs and "/".</summary>
internal static class Hints
{
    /// <summary>A job can be claimed.</summary>
    public const string Job = "j";

    /// <summary>There are new events for pages.</summary>
    public const string Event = "e";

    /// <summary>Detailed logging was switched.</summary>
    public const string Log = "log";

    /// <summary>Followed by the ID of a job that should be cancelled.</summary>
    public const string Cancel = "cancel:";

    /// <summary>
    /// Followed by <c>contact/{environment}/{id}</c>, <c>site/{environment}/{site}</c>, <c>path/{environment}/{path}</c> or
    /// <c>row/{environment}/{table}/{id}</c>. An empty row ID clears the whole table.
    /// </summary>
    public const string Access = "access:";

    /// <summary>
    /// Followed by <c>{environment}/{id}</c>: a column of a contact changed that is only for people. Without the ID, any contact can have changed.
    /// </summary>
    public const string Card = "card:";
}
