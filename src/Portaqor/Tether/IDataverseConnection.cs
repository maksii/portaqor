using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Threshold;

namespace Portaqor.Tether;

/// <summary>
/// Requests to Dataverse for the originator of a call. Every method needs a <see cref="RowAccess"/>, or something that Threshold
/// made with one, so a forgotten filter does not compile. Singleton, safe for concurrent use.
/// </summary>
/// <remarks>
/// <para>
/// Each method passes the gate of the call, takes a slot of its lane (<see cref="CallState.Kind"/> and public or not), measures its
/// time, repeats reads after 429 and 503, and never repeats a write whose answer was lost.
/// </para>
/// <para>
/// Every write calls <see cref="CallEffects.Begin"/> first and <see cref="CallEffects.Refused"/> after a definite refusal.
/// Refusals of Dataverse: 403 and 404 throw <see cref="ErrorCode.Denied"/>, 412 <see cref="ErrorCode.Conflict"/>, 401, 429, 5xx and
/// lost connections <see cref="ErrorCode.Unavailable"/> with the waiting time, everything else <see cref="ErrorCode.Failed"/>. What a
/// plug-in or workflow refuses is <see cref="ErrorCode.Invalid"/>, also with the status 500. Texts of Dataverse go to the log only,
/// except that of such a refusal, which the handler finds in <see cref="PortaqorException.PlugInMessage"/>. A key that exists already
/// (0x80040237, 0x80060892, and 0x80073002 of the bulk messages) is <see cref="ErrorCode.Conflict"/> too, so an interrupted import
/// can tell its own rows from failed ones.
/// </para>
/// </remarks>
internal interface IDataverseConnection
{
    /// <summary>
    /// What Dataverse lets the user of the contact do with a row, with its record filters and everything else that it applies. Null for a table whose
    /// rows have no owner, for which Dataverse does not answer this.
    /// </summary>
    Task<Privilege?> RightsAsync(CallState call, RowAccess.Mapped access, string table, Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Reads one row if <paramref name="access"/> allows it, with one request. A row that does not exist and a row that is not allowed
    /// both give null.
    /// </summary>
    Task<CheckedRow?> FindAsync(CallState call, RowAccess access, string table, Guid id, IReadOnlyCollection<string> columns, CancellationToken cancellationToken);

    /// <summary>
    /// Reads one page. The filter of <paramref name="access"/> stays separate from the consumer's filter. The columns of the query
    /// are checked against <paramref name="rules"/>, and the limits of 15 links and 500 conditions before sending. With
    /// <see cref="RowAccess.Refused"/> the page is empty without a request. The primary key of the main table is always allowed in columns and
    /// conditions.
    /// </summary>
    /// <remarks><c>page</c>: The token is bound to call, query and size; a foreign one throws <see
    /// cref="ErrorCode.Invalid"/>.</remarks>
    Task<Page<Row>> QueryAsync(CallState call, RowAccess access, DataRules rules, FetchQuery query, PageRequest page, CancellationToken cancellationToken);

    /// <summary>
    /// Asks, as the application user, whether rows exist. Several questions share one request. For checks of Threshold.
    /// </summary>
    /// <returns>One answer for each question, in the same order. A partly failed answer throws.</returns>
    Task<IReadOnlyList<bool>> ExistAsync(CallState call, IReadOnlyList<(string Table, RowPredicate Where)> questions, CancellationToken cancellationToken);

    /// <summary>Changes exactly the version that was checked. Returns the row with its new version, or null when Dataverse sent none.</summary>
    Task<CheckedRow?> UpdateAsync(CallState call, CheckedUpdate update, CancellationToken cancellationToken);

    /// <summary>Creates a row. An ID that exists already is an error, never an update.</summary>
    Task CreateAsync(CallState call, CheckedCreate create, CancellationToken cancellationToken);

    /// <summary>Creates rows of one table and one access, in as few requests as possible. A failed row does not stop the others.</summary>
    /// <returns>Null for a created row, else its error, in the same order.</returns>
    Task<IReadOnlyList<PortaqorException?>> CreateManyAsync(CallState call, IReadOnlyList<CheckedCreate> creates, CancellationToken cancellationToken);

    /// <summary>Deletes exactly the version that was checked.</summary>
    Task DeleteAsync(CallState call, CheckedRow row, CancellationToken cancellationToken);

    Task LinkAsync(CallState call, CheckedLink link, CancellationToken cancellationToken);

    Task UnlinkAsync(CallState call, CheckedLink link, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the content of a checked note, block by block while it is read. The blocks are asked for with POST and are still no effect. The caller
    /// disposes the stream.
    /// </summary>
    Task<Stream> OpenNoteFileAsync(CallState call, CheckedRow note, CancellationToken cancellationToken);

    /// <summary>Creates a note with a file. Nothing exists before the last request, so only that one is an effect.</summary>
    /// <remarks>
    /// <c>note</c>: With name and content type of the file.<br/>
    /// <c>content</c>: Read once to its end. When reading fails nothing is created.<br/>
    /// <c>beforeCommit</c>: Runs directly before the last request, for the second check of a long upload. An exception ends the upload.
    /// </remarks>
    Task CreateNoteFileAsync(CallState call, CheckedCreate note, Stream content, Func<CancellationToken, Task> beforeCommit, CancellationToken cancellationToken);

    /// <summary>
    /// The same for the file of a note that exists. Dataverse does not compare versions here, so <c>beforeCommit</c> must do it.
    /// </summary>
    Task ReplaceNoteFileAsync(CallState call, CheckedUpdate note, Stream content, Func<CancellationToken, Task> beforeCommit, CancellationToken cancellationToken);
}

/// <summary>
/// Questions of Portaqor itself to Dataverse as an application user: roles, permissions, settings, staff, change tracking. It writes nothing.
/// Singleton, safe for concurrent use.
/// </summary>
/// <remarks>
/// It repeats, limits and translates errors like <see cref="IDataverseConnection"/>. It knows no call: a fact is loaded once for many callers, so it
/// must not wait at the gate of one of them, and whoever waits measures the time. Instead every method is told which of the two application users
/// asks. A fact that several share uses that of the first caller, and the regular refresh <see cref="DataversePurpose.Pages"/>.
/// </remarks>
internal interface IApplicationConnection
{
    /// <summary>Other internal requests in this lane are waiting for capacity and further requests may still queue.</summary>
    bool HasQueue(EnvironmentRuntime environment, DataversePurpose purpose) => false;

    /// <summary>All rows of a query, read to the end. A page that fails fails the whole call.</summary>
    Task<IReadOnlyList<Row>> QueryAsync(EnvironmentRuntime environment, FetchQuery query, DataversePurpose purpose, CancellationToken cancellationToken);

    /// <summary>
    /// Several queries in one request, each read to the end. Another number of answers than questions, or one failed part, fails all.
    /// </summary>
    Task<IReadOnlyList<IReadOnlyList<Row>>> QueryManyAsync(
        EnvironmentRuntime environment, IReadOnlyList<FetchQuery> queries, DataversePurpose purpose, CancellationToken cancellationToken);

    /// <summary>
    /// The IDs of the rows that a predicate allows, for the plan that resolves them first and then uses <see cref="RowPredicate.In"/>.
    /// The filter is written by the same translator as for lists and checks. <see cref="RowPredicate.Nothing"/> gives no ID without a
    /// request, and <see cref="RowPredicate.Everything"/> throws.
    /// </summary>
    /// <remarks><c>most</c>: Normally 900.</remarks>
    /// <returns>Null when there are more than <c>most</c>. The caller then refuses and never uses a part.</returns>
    Task<IReadOnlyList<Guid>?> FindIdsAsync(
        EnvironmentRuntime environment, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken);

    /// <summary>Checks the mapped user's rights as that user, in the same shared read as the row.</summary>
    Task<Privilege?> MappedRightsAsync(
        EnvironmentRuntime environment, MappedUser user, TableInfo table, Guid id, DataversePurpose purpose, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>An ID-only permission check shared by several calls, as the user of one contact.</summary>
    Task<IReadOnlyList<Row>?> FindMappedAsync(
        EnvironmentRuntime environment, MappedUser user, string table, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Like <see cref="FindIdsAsync"/>, with the columns needed to check the same rows. Null when there are too many.</summary>
    Task<IReadOnlyList<Row>?> FindRowsAsync(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, RowPredicate where, int most, DataversePurpose purpose, CancellationToken cancellationToken);

    /// <summary>
    /// The IDs of these rows and of all rows below them in the hierarchy of the table, each once and read to the end. No root gives
    /// no ID, without a request.
    /// </summary>
    /// <remarks>
    /// The query has the hierarchy operator on the primary key and nothing else.<br/>
    /// <c>most</c>: As for <see cref="FindIdsAsync"/>.
    /// </remarks>
    /// <returns>Null when there are more than <c>most</c>.</returns>
    Task<IReadOnlyList<Guid>?> FindWithDescendantsAsync(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<Guid> roots, int most, DataversePurpose purpose, CancellationToken cancellationToken);

    /// <summary>
    /// One page of changes, always as the application user for jobs. When the marker is no longer valid, <see cref="ChangePage.MustReadAgain"/> is true and there are no rows.
    /// </summary>
    /// <remarks><c>marker</c>: From the last page. Null starts with all rows.</remarks>
    Task<ChangePage> ReadChangesAsync(
        EnvironmentRuntime environment, string table, IReadOnlyCollection<string> columns, string? marker, CancellationToken cancellationToken);

    /// <summary>
    /// The security roles of a person, given directly or through any team, for the staff page. It is the only way to see a role through an Entra
    /// group at once: the rows of <c>teammembership</c> change only when that person opens Dataverse. Never cached. An unknown person has no roles.
    /// </summary>
    /// <remarks>
    /// Exactly <c>GET RetrieveAadUserRoles(DirectoryObjectId={objectId:D})?$select=roleid,_parentrootroleid_value</c> as
    /// <see cref="DataversePurpose.Pages"/>, with every page read. It has places of its own in the budget, so it never waits behind other work.
    /// </remarks>
    /// <returns>For each role <c>_parentrootroleid_value</c>, or <c>roleid</c> when that is empty, each ID once.</returns>
    Task<IReadOnlyList<Guid>> FindRootRolesAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken);

    /// <summary>Whether a person has an enabled user, for the staff page. Never cached, and with its own places as <see cref="FindRootRolesAsync"/>.</summary>
    /// <remarks>The user is found with a filter, because an address with the key would create a missing one.</remarks>
    Task<bool> HasEnabledUserAsync(EnvironmentRuntime environment, Guid objectId, CancellationToken cancellationToken);

    /// <summary>The privileges of one security role with their depth. A role that does not exist has none.</summary>
    /// <remarks>Exactly <c>GET RetrieveRolePrivilegesRole(RoleId={roleId:D})</c>. An entry in another form fails the whole answer.</remarks>
    Task<IReadOnlyList<RolePrivilege>> ReadRolePrivilegesAsync(EnvironmentRuntime environment, Guid roleId, DataversePurpose purpose, CancellationToken cancellationToken);

    /// <summary>Both application users and the organization. Read once for each environment and then known.</summary>
    Task<ApplicationIdentity> WhoAmIAsync(EnvironmentRuntime environment, CancellationToken cancellationToken);

    /// <summary>
    /// The organization that answers now, asked every time: after a copy or restore it can be another one at the same address. Then what
    /// <see cref="WhoAmIAsync"/> knows of the old one is dropped.
    /// </summary>
    Task<Guid> ReadOrganizationAsync(EnvironmentRuntime environment, CancellationToken cancellationToken);
}

/// <remarks>
/// <c>Depth</c>: Such as <c>Global</c> or <c>RecordFilter</c>, as Dataverse writes it.<br/>
/// <c>RecordFilter</c>: The row of <c>recordfilter</c>. Null when there is none.
/// </remarks>
internal sealed record RolePrivilege(string Name, string Depth, Guid? RecordFilter);

/// <remarks>
/// <c>Marker</c>: For the next call. Store it together with the handled rows.<br/>
/// <c>HasMore</c>: Another page follows at once.
/// </remarks>
internal sealed record ChangePage(IReadOnlyList<Row> Changed, IReadOnlyList<Guid> Deleted, string? Marker, bool HasMore, bool MustReadAgain);

/// <remarks>The two users can be the same. A change by either of them is an own change of Portaqor.</remarks>
internal sealed record ApplicationIdentity(Guid PagesUserId, Guid JobsUserId, Guid OrganizationId);

/// <summary>Makes the Dataverse members of a context. Singleton.</summary>
internal interface IDataverseFactory
{
    /// <summary>
    /// Every use writes a log entry with the reason. The application user follows from the kind of the call: jobs, events, catch-up and webhooks
    /// use the one for jobs, everything else the one for pages.
    /// </summary>
    IDataverse CreateApplication(CallState call, string reason);

    /// <summary>
    /// The row of the call. Its writes go through <see cref="IAccessControl"/> with the rules of the registration, and it keeps
    /// <see cref="CallState.Row"/> up to date. When Dataverse sent no row after an update, it keeps ID and table and reads again before the
    /// next use.
    /// </summary>
    IRecord CreateRecord(CallState call, CheckedRow row);

    /// <summary>Takes the access from <see cref="CallState.Decision"/> again for every page, because it can shrink while a job runs.</summary>
    IRecordList CreateList(CallState call);

    INewRecords CreateNewRecords(CallState call);
}
