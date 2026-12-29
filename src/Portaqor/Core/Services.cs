using Portaqor.Pipeline;
namespace Portaqor;

/// <summary>Jobs, seen from a handler. The rules of the job are checked for the current originator.</summary>
public interface IJobs
{
    /// <summary>Starts a job and returns its ID at once.</summary>
    /// <param name="job">Registered name.</param>
    /// <param name="input">Input of the registered type.</param>
    /// <param name="cancellationToken">Ends with the call.</param>
    Task<Guid> StartAsync<TInput>(string job, TInput input, CancellationToken cancellationToken) where TInput : class;

    /// <summary>Starts a job with <c>AcceptsFile</c> and gives it the file of the current call.</summary>
    /// <inheritdoc cref="StartAsync{TInput}(string,TInput,CancellationToken)"/>
    Task<Guid> StartAsync<TInput>(string job, TInput input, IncomingFile file, CancellationToken cancellationToken) where TInput : class;

    /// <summary>Sends an input that a job waits for, for example when another system reports a payment.</summary>
    Task SendInputAsync<TValue>(Guid jobId, string input, TValue value, CancellationToken cancellationToken) where TValue : class;

    /// <summary>Asks a job to stop. Nothing happens when it has ended.</summary>
    Task CancelAsync(Guid jobId, CancellationToken cancellationToken);
}

/// <summary>How a registered message or broadcast reaches the pages of each recipient.</summary>
public enum LiveDelivery
{
    /// <summary>Send the message to every authorized stream. This is the default.</summary>
    AllTabs = 0,

    /// <summary>Store the message for one active tab per signed-in recipient. An unacknowledged message may be delivered again.</summary>
    OneActiveTab = 1,
}

/// <summary>Tells pages about changes. A message has at most 64 KB. The registration determines its <see cref="LiveDelivery"/>.</summary>
public interface ILive
{
    /// <summary>Server actions for conversations on this call's site. Each action needs explicit permission in the registration.</summary>
    IConversationControl Conversations => throw new NotSupportedException("This implementation cannot control conversations.");

    /// <summary>Active authorized subscriptions on scopes that opted in.</summary>
    ILivePresence Presence => throw new NotSupportedException("This implementation cannot read presence.");

    /// <summary>Says that something changed. Pages that may see it then read it again.</summary>
    Task ChangedAsync(string scope, ScopeKey key, CancellationToken cancellationToken);

    /// <summary>Sends a registered message to the pages that follow a scope.</summary>
    Task SendAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class;

    /// <summary>Sends a registered message to signed-in contacts matching any listed ID or web role on this call's sites.</summary>
    Task SendAsync<TMessage>(LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot target an audience.");

    /// <summary>Limits the audience to authorized streams following this scope and key on this call's sites.</summary>
    Task SendAsync<TMessage>(string scope, ScopeKey key, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot target a scoped audience.");

    /// <summary>Sends a scoped message to the other contacts following this key. Excludes every tab of the sending contact.</summary>
    Task SendToOthersAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot exclude the sending contact.");

    /// <summary>Sends a scoped message only to the sending contact's pages following this key.</summary>
    Task SendToSelfAsync<TMessage>(string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot restrict a scoped message to its sender.");

    /// <summary>Sends a registered broadcast on the sites of this call. Only <see cref="LiveDelivery.AllTabs"/> includes visitor job streams.</summary>
    Task BroadcastAsync<TMessage>(TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot broadcast.");

    /// <summary>Sends a registered message to one contact.</summary>
    Task SendToContactAsync<TMessage>(Guid contactId, TMessage message, CancellationToken cancellationToken) where TMessage : class;

    /// <summary>Sends a registered message to the pages that follow a scope. Selects the registration by name and returns the ID for withdrawal.</summary>
    Task<Guid> SendAsync<TMessage>(string name, string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot send a named message.");

    /// <summary>Sends a registered message to signed-in contacts matching any listed ID or web role on this call's sites. Selects the registration by name and returns the ID for withdrawal.</summary>
    Task<Guid> SendAsync<TMessage>(string name, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot send a named message.");

    /// <summary>Limits the audience to authorized streams following this scope and key on this call's sites. Selects the registration by name and returns the ID for withdrawal.</summary>
    Task<Guid> SendAsync<TMessage>(string name, string scope, ScopeKey key, LiveAudience audience, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot send a named message.");

    /// <summary>Sends a scoped message to the other contacts following this key. Excludes every tab of the sending contact. Selects the registration by name and returns the ID for withdrawal.</summary>
    Task<Guid> SendToOthersAsync<TMessage>(string name, string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot send a named message.");

    /// <summary>Sends a scoped message only to the sending contact's pages following this key. Selects the registration by name and returns the ID for withdrawal.</summary>
    Task<Guid> SendToSelfAsync<TMessage>(string name, string scope, ScopeKey key, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot send a named message.");

    /// <summary>Sends a registered broadcast on the sites of this call. Only <see cref="LiveDelivery.AllTabs"/> includes visitor job streams. Selects the registration by name and returns the ID for withdrawal.</summary>
    Task<Guid> BroadcastAsync<TMessage>(string name, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot send a named message.");

    /// <summary>Sends a registered message to one contact. Selects the registration by name and returns the ID for withdrawal.</summary>
    Task<Guid> SendToContactAsync<TMessage>(string name, Guid contactId, TMessage message, CancellationToken cancellationToken) where TMessage : class =>
        throw new NotSupportedException("This implementation cannot send a named message.");

    /// <summary>
    /// Removes a named send from replay and pending notifications. Only the original sender on the originating site can do this.
    /// An unknown or already withdrawn ID has no effect. Deliveries already in progress cannot be recalled.
    /// </summary>
    Task WithdrawAsync(Guid messageId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This implementation cannot withdraw a message.");
}

/// <summary>Identifies one scope: a row ID, or the consumer's own key.</summary>
public readonly record struct ScopeKey
{
    private readonly string? _value;

    /// <summary>A key: 1 to 64 letters, digits, <c>_</c> or <c>-</c>. Anything else is refused as <see cref="ErrorCode.Invalid"/>.</summary>
    public ScopeKey(string value)
    {
        if (!Names.IsScopeKey(value)) throw new PortaqorException(ErrorCode.Invalid, "A scope key has 1 to 64 letters, digits, '_' or '-'.");
        _value = value;
    }

    /// <summary>The key as text.</summary>
    public string Value => _value ?? throw new InvalidOperationException("The scope key is empty.");

    /// <summary>The key of a record scope.</summary>
    public static implicit operator ScopeKey(Guid recordId) => new(recordId.ToString("D"));

    /// <summary>The key of a scope without a record.</summary>
    public static implicit operator ScopeKey(string value) => new(value);
}

/// <summary>
/// Temporary state shared by the pages that follow a scope. Every entry expires on its own; setting it again renews it. Pages
/// are told about each change.
/// </summary>
/// <remarks>
/// The name of an entry has the form of a <see cref="ScopeKey"/>, for example the ID of a contact or the name of a field. A value has at most
/// 64 KB. For a contact or visitor the rule of the scope is checked, also for reading.
/// </remarks>
public interface ISharedState
{
    /// <summary>Entries that have not expired, by entry name.</summary>
    Task<IReadOnlyDictionary<string, TValue>> GetAsync<TValue>(string name, ScopeKey key, CancellationToken cancellationToken) where TValue : class;

    /// <summary>Sets an entry with its own lifetime and optional audience, within the registration's limits.</summary>
    Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, StateWriteOptions options, CancellationToken cancellationToken) where TValue : class =>
        throw new NotSupportedException("This implementation cannot set a lifetime per entry.");

    /// <summary>Sets or renews an entry and restricts its reads and change hints to the selected audience on this site.</summary>
    Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, LiveAudience audience, CancellationToken cancellationToken) where TValue : class =>
        throw new NotSupportedException("This implementation cannot target a state audience.");

    /// <summary>Sets or renews an entry, whoever set it before. The new value has no audience restriction.</summary>
    Task SetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, CancellationToken cancellationToken) where TValue : class;

    /// <summary>
    /// Sets or renews an entry unless another originator holds it. False when somebody else does. This is an advisory lock: it
    /// informs people and does not protect data.
    /// </summary>
    Task<bool> TrySetAsync<TValue>(string name, ScopeKey key, string entry, TValue value, CancellationToken cancellationToken) where TValue : class;

    /// <summary>Removes an entry.</summary>
    Task RemoveAsync(string name, ScopeKey key, string entry, CancellationToken cancellationToken);

    /// <summary>
    /// Removes every entry of a key, whoever set it. Pages are told once for all of them, and not at all when there was none. This is part of the
    /// same transaction as <see cref="RemoveAsync"/>.
    /// </summary>
    Task ClearAsync(string name, ScopeKey key, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This implementation cannot clear shared state.");

    /// <summary>
    /// Adds a value to a list and removes the oldest additions beyond <paramref name="keep"/>, for example for the last changes by other people. No
    /// addition is lost or replaces another one, however many come at once. This is part of the same transaction as <see cref="SetAsync{TValue}(string, ScopeKey, string, TValue, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// Portaqor names the entry. In <see cref="GetAsync"/> the ordinal order of these names is the order of the additions, the oldest first. Entries that were set by
    /// name do not count and are never removed. Each addition ends by itself after the time of the state.
    /// </remarks>
    /// <param name="name">Name of the state.</param>
    /// <param name="key">Key of its scope.</param>
    /// <param name="value">The new value.</param>
    /// <param name="keep">How many additions stay, 1 to 100.</param>
    /// <param name="cancellationToken">Ends with the call.</param>
    Task AppendAsync<TValue>(string name, ScopeKey key, TValue value, int keep, CancellationToken cancellationToken) where TValue : class =>
        throw new NotSupportedException("This implementation cannot append to shared state.");

    /// <summary>
    /// Changes an entry from its current value, whoever set it. When somebody else changes it at the same time, <paramref name="change"/> runs again with the newer
    /// value, so no change is lost. Like <see cref="TrySetAsync"/> it takes effect at once, also when the handler fails later.
    /// </summary>
    /// <param name="name">Name of the state.</param>
    /// <param name="key">Key of its scope.</param>
    /// <param name="entry">Name of the entry.</param>
    /// <param name="change">
    /// Gets the current value, or null when there is no entry, and returns the next one, or null to remove the entry. It can run several times, so it must
    /// only calculate.
    /// </param>
    /// <param name="cancellationToken">Ends with the call.</param>
    /// <returns>The value that is stored now.</returns>
    Task<TValue?> UpdateAsync<TValue>(string name, ScopeKey key, string entry, Func<TValue?, TValue?> change, CancellationToken cancellationToken) where TValue : class =>
        throw new NotSupportedException("This implementation cannot update shared state.");
}

/// <summary>
/// Cached roles, permissions and access paths. A change in Dataverse applies by itself when an entry expires; clearing applies it
/// at once, on every instance.
/// </summary>
public interface IAccessCache
{
    /// <summary>Forgets what is known about one contact, on every site of this environment.</summary>
    ValueTask ClearContactAsync(Guid contactId, CancellationToken cancellationToken);

    /// <summary>Forgets the web roles, table permissions and contacts of a site of this environment.</summary>
    /// <param name="site">Name of the site.</param>
    /// <param name="cancellationToken">Ends with the call.</param>
    ValueTask ClearSiteAsync(string site, CancellationToken cancellationToken);
}

/// <summary>
/// Turns IDs of contacts into something that people can read, for example for a list of viewers. The values are read as the application and kept in
/// the memory of each instance for a short time. They are never stored.
/// </summary>
public interface IContacts
{
    /// <summary>
    /// Reads the registered columns of these contacts, with one request to Dataverse for up to 400 that are not in memory.
    /// <b>No permission is checked</b>: ask only for contacts that the caller may know, and return only what the caller may see.
    /// </summary>
    /// <param name="ids">At most 5,000 contacts of the environment of the call. The same one can come several times.</param>
    /// <param name="cancellationToken">Ends with the call.</param>
    /// <returns>Missing contacts are omitted. Inactive contacts are omitted unless the host sets <see cref="ContactCardOptions.IncludeInactive"/>.</returns>
    Task<IReadOnlyDictionary<Guid, Row>> DescribeAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Ask for cards no older than the shorter of the registered age and this age. Zero forces a refresh.</summary>
    Task<IReadOnlyDictionary<Guid, Row>> DescribeAsync(IEnumerable<Guid> ids, TimeSpan maxAge, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This implementation cannot override the age of a card.");
}

/// <summary>Limits of contact reads as the application, per host.</summary>
public sealed record ContactCardOptions
{
    /// <summary>Include inactive contacts. By default Dataverse returns active contacts only.</summary>
    public bool IncludeInactive { get; init; }

    /// <summary>Keep cards in memory between requests. False always asks Dataverse and retains no answer in the cache.</summary>
    public bool Cache { get; init; } = true;

    /// <summary>Maximum age of a cached card, from one second to one hour.</summary>
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Cache weight per environment, 1 to 10,000. Each card costs one plus one per 500 characters.</summary>
    public int Capacity { get; init; } = 10_000;

    /// <summary>Maximum number of distinct contacts per call, 1 to 5,000.</summary>
    public int MaxContacts { get; init; } = 5_000;

    /// <summary>Maximum contacts per Dataverse query, 1 to 400.</summary>
    public int BatchSize { get; init; } = 400;
}

/// <summary>Outgoing webhooks.</summary>
public interface IWebhooks
{
    /// <summary>Queues a registered payload for every configured receiver of its type.</summary>
    Task SendAsync<TPayload>(TPayload payload, CancellationToken cancellationToken) where TPayload : class;
}

/// <summary>A file that arrived with a call or belongs to a job.</summary>
public abstract class IncomingFile
{
    /// <summary>File name without a path. Not trusted.</summary>
    public abstract string Name { get; }

    /// <summary>Content type found from the first bytes and the extension.</summary>
    public abstract string ContentType { get; }

    /// <summary>
    /// Opens the content. In an operation it is the request itself, so this works once. A job can open its file again.
    /// </summary>
    public abstract Task<Stream> OpenReadAsync(CancellationToken cancellationToken);
}

/// <summary>A file returned by an operation. Portaqor disposes the content after sending it, always as a download.</summary>
/// <param name="Name">File name for the browser.</param>
/// <param name="ContentType">Content type.</param>
/// <param name="Content">The content.</param>
public sealed record OutgoingFile(string Name, string ContentType, Stream Content);

/// <summary>
/// Checks files for harmful content. Register one as a normal service; every upload then waits in temporary storage until it is
/// checked. With <c>Portaqor:Files:RequireScanner</c>, startup fails without one.
/// </summary>
public interface IFileScanner
{
    /// <summary>True when the file is clean. An exception or a timeout refuses the file.</summary>
    Task<bool> IsCleanAsync(IncomingFile file, CancellationToken cancellationToken);
}

/// <summary>
/// Checks whether a file is what one operation, job or files registration needs, for example an order in XML. Add it there with <c>ChecksFile</c>. It
/// runs after the <see cref="IFileScanner"/> of the host and before the handler or the job, so the page learns of a wrong file at once.
/// </summary>
public interface IFileCheck
{
    /// <summary>
    /// Null when the file fits. Otherwise a short text that tells the user what is wrong. The page gets it as the message of the field <c>file</c>, with
    /// status 400. It is also logged, so repeat nothing from the file. Catch what a parser throws for a file that it cannot read: an exception counts as
    /// a failure of the service, and no answer within <c>Portaqor:Files:Scan</c> as an outage.
    /// </summary>
    Task<string?> FindProblemAsync(IncomingFile file, CancellationToken cancellationToken);
}

/// <summary>
/// Holds the bytes of temporary files. PostgreSQL is built in; register another one as a normal service. Portaqor itself keeps
/// names, owners, sizes and expiry times, and deletes every file.
/// </summary>
public interface ITemporaryFileStore
{
    /// <summary>
    /// Saves a file under a new ID. When this throws or is cancelled, for example because the file is too large, no part of it
    /// may remain readable; Portaqor then calls <see cref="DeleteAsync"/>.
    /// </summary>
    Task SaveAsync(Guid id, Stream content, CancellationToken cancellationToken);

    /// <summary>Opens a file, or returns null when it is gone.</summary>
    Task<Stream?> OpenReadAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a file. Succeeds when there is none. It must also remove what a <see cref="SaveAsync"/> has left that never ended, because
    /// after a crash nothing else does.
    /// </summary>
    Task DeleteAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>Error codes of the HTTP API.</summary>
public enum ErrorCode
{
    /// <summary>Input does not match. Status 400.</summary>
    Invalid,

    /// <summary>Token missing, expired or not accepted. Status 401.</summary>
    SignIn,

    /// <summary>Not allowed, or the record does not exist. Status 403.</summary>
    Denied,

    /// <summary>The record changed meanwhile. Status 409.</summary>
    Conflict,

    /// <summary>The same request is still running. Status 409.</summary>
    InProgress,

    /// <summary>The same request stopped in the middle. Status 409.</summary>
    OutcomeUnknown,

    /// <summary>File or body too large. Status 413.</summary>
    TooLarge,

    /// <summary>File type or content type refused. Status 415.</summary>
    WrongType,

    /// <summary>Idempotency key used with different content. Status 422.</summary>
    KeyReused,

    /// <summary>Too many calls. Status 429.</summary>
    Limited,

    /// <summary>The code of the consumer, or an answer nobody expected, failed. Status 500.</summary>
    Failed,

    /// <summary>Dataverse, PostgreSQL or an outside service cannot answer. Status 503.</summary>
    Unavailable,
}

/// <summary>
/// An error with a code. Portaqor throws it, and a handler can throw it to refuse a call. In a job, <see cref="ErrorCode.Invalid"/>
/// and <see cref="ErrorCode.Denied"/> fail it without another attempt.
/// </summary>
public sealed class PortaqorException : Exception
{
    /// <summary>Creates an error.</summary>
    /// <param name="code">The code for the page.</param>
    /// <param name="logMessage">Only for the logs.</param>
    /// <param name="innerException">The cause.</param>
    public PortaqorException(ErrorCode code, string logMessage, Exception? innerException = null)
        : base(logMessage, innerException) => Code = code;

    private PortaqorException(IReadOnlyDictionary<string, string[]> fields)
        : this(ErrorCode.Invalid, $"Refused fields: {string.Join(", ", fields.Keys)}.") => Fields = fields;

    /// <summary>The code for the page.</summary>
    public ErrorCode Code { get; }

    /// <summary>
    /// What a plug-in or synchronous workflow of Dataverse said when it refused a change, else null. It can hold personal data: Portaqor neither
    /// logs nor stores it outside detailed logging, and <see cref="Exception.ToString"/> does not contain it. Show or keep it only if you know what
    /// your plug-in writes.
    /// </summary>
    public string? PlugInMessage { get; internal init; }

    /// <summary>
    /// The same request must not come again, although nothing has happened: a code in it that works once can be used up. So a page gets no
    /// <c>Retry-After</c>, which would make the client send it again by itself.
    /// </summary>
    internal bool NeedsNewInput { get; init; }

    /// <summary>
    /// Set it when the other system has certainly done nothing, for example because it answered that it takes no work now. <c>StartOnceAsync</c> may
    /// then start again. Portaqor knows it by itself for a request that its own clients never sent.
    /// </summary>
    public bool NothingHappened { get; init; }

    /// <summary>Messages for the page by field, only for <see cref="ErrorCode.Invalid"/>. Null when no field was named.</summary>
    public IReadOnlyDictionary<string, string[]>? Fields { get; }

    /// <summary>
    /// When a repetition makes sense, for example what another system has sent as <c>Retry-After</c>. Null when nothing is known.
    /// </summary>
    /// <remarks>
    /// A job runs again after this time, or up to a fifth later so that many jobs do not come back at once. More than one day counts as one day, and
    /// zero or less as null. It changes neither which codes end a job nor how many attempts it has. A page gets it as <c>Retry-After</c>, but after
    /// <see cref="ErrorCode.Unavailable"/> only when nothing can have happened yet.
    /// </remarks>
    public TimeSpan? RetryAfter
    {
        get;
        init => field = value > TimeSpan.Zero ? value > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : value : null;
    }

    /// <summary>
    /// Why the call failed, for the script of the page: a name of your choice such as <c>lines_closed</c>, with at most 100 letters, digits, <c>_</c>,
    /// <c>-</c> and dots. The page gets it beside the code in 4xx responses and in the state of a failed job.
    /// </summary>
    public string? Reason
    {
        get;
        init => field = PageFailure.CheckReason(value);
    }

    /// <summary>
    /// Data for the page in 4xx responses and job state, such as the IDs of closed lines. It is written as JSON at once. Above 4 KB the page
    /// gets <c>detailsOmitted</c> in its place. Everybody who may see the job sees it, so it holds nothing secret.
    /// </summary>
    public object? Details
    {
        get;
        init => (field, DetailsJson) = (value, PageFailure.SerializeDetails(value));
    }

    internal byte[]? DetailsJson { get; private init; }

    /// <summary>
    /// Refuses the input as <see cref="ErrorCode.Invalid"/> because of one field.
    /// </summary>
    /// <param name="field">Name of the field as the page sends it.</param>
    /// <param name="message">Shown on the page. Staff read it too, without the values of the input that it repeats. The log gets only the name of the field.</param>
    public static PortaqorException InvalidField(string field, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return Refuse(new Dictionary<string, string[]> { [field] = [message] });
    }

    /// <summary>
    /// Refuses the input as <see cref="ErrorCode.Invalid"/> because of several fields, so that the page can show all of them at once.
    /// </summary>
    /// <param name="fields">
    /// The messages for the page by the name of the field as the page sends it. At least one field, and at least one message for each.
    /// Staff read them too, without the values of the input that they repeat. The log gets only the names of the fields.
    /// </param>
    public static PortaqorException InvalidFields(IReadOnlyDictionary<string, string[]> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        // A copy: the caller may go on collecting in the same dictionary.
        var copy = new Dictionary<string, string[]>(fields.Count, StringComparer.Ordinal);
        foreach (var (field, messages) in fields)
        {
            if (string.IsNullOrWhiteSpace(field)) throw new ArgumentException("Every field needs a name.", nameof(fields));
            if (messages is null || messages.Length == 0 || messages.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException($"The field '{field}' needs at least one message, and none may be empty.", nameof(fields));
            if (!copy.TryAdd(field, [.. messages])) throw new ArgumentException($"The field '{field}' is named twice.", nameof(fields));
        }

        return copy.Count > 0 ? Refuse(copy) : throw new ArgumentException("Name at least one field.", nameof(fields));
    }

    /// <summary>For input that Portaqor itself has checked. The messages of an attribute of the consumer can be empty.</summary>
    internal static PortaqorException Refuse(IReadOnlyDictionary<string, string[]> fields) => new(fields);
}

/// <summary>Fails a job without another attempt.</summary>
/// <param name="message">Stored with the job and shown to everybody who may watch it.</param>
/// <param name="innerException">The cause, only for the logs.</param>
public sealed class PermanentJobException(string message, Exception? innerException = null) : Exception(message, innerException)
{
    /// <summary>
    /// Why the call failed, for the script of the page: a name of your choice such as <c>lines_closed</c>, with at most 100 letters, digits, <c>_</c>,
    /// <c>-</c> and dots. The page gets it beside the code, so it never has to read a text.
    /// </summary>
    public string? Reason
    {
        get;
        init => field = PageFailure.CheckReason(value);
    }

    /// <summary>
    /// Data for the page that belongs to <see cref="Reason"/>, such as the IDs of the closed lines. It is written as JSON at once. Above 4 KB the page
    /// gets <c>detailsOmitted</c> in its place. Everybody who may see the job sees it, so it holds nothing secret.
    /// </summary>
    public object? Details
    {
        get;
        init => (field, DetailsJson) = (value, PageFailure.SerializeDetails(value));
    }

    internal byte[]? DetailsJson { get; private init; }

    /// <summary>
    /// The job's specific error code, or null for an ordinary failure. An unconfirmed <c>StartOnceAsync</c> step has
    /// <c>outcome_unknown</c>, so a handler can identify uncertain work without parsing the message.
    /// </summary>
    public string? Code { get; internal init; }
}
