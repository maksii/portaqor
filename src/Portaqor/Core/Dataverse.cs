namespace Portaqor;

/// <summary>
/// One row that was checked. There is no way from here to another row.
/// </summary>
/// <remarks>
/// <para>
/// <b>Reading into a type:</b> each property is a column, named by <c>[JsonPropertyName]</c> or by the property name in lower
/// case. Only declared columns can be read. A lookup is read as <see cref="Guid"/> or <see cref="RowReference"/>. The name
/// <c>{column}@label</c> gives the text of a choice or lookup, and <c>{alias}.{column}</c> a column of a joined table.
/// <see cref="Row"/> can be used instead of a type. A property whose column was not read is an error; mark others with
/// <c>[JsonIgnore]</c>.
/// </para>
/// <para>
/// <b>Writing values:</b> an object with one property for each column, by the same naming, or a dictionary from column to value.
/// A null value clears the column; a column that is not mentioned stays as it is. A lookup takes a <see cref="Guid"/>, or a
/// <see cref="RowReference"/> when several tables are possible.
/// </para>
/// </remarks>
public interface IRecord
{
    /// <summary>ID of the row.</summary>
    Guid Id { get; }

    /// <summary>Table of the row.</summary>
    string Table { get; }

    /// <summary>
    /// Version of the row when it was read. Send it to the page and declare <c>ExpectsVersion</c>, so that a save after somebody
    /// else's save is refused. Compare it only for equality. A result type receives it in a property marked
    /// <c>[JsonPropertyName("@version")]</c>.
    /// </summary>
    string Version { get; }

    /// <summary>Reads the row. The first call usually costs nothing, because the row was read together with the check.</summary>
    Task<T> ReadAsync<T>(CancellationToken cancellationToken) where T : class;

    /// <summary>
    /// Updates declared columns. The row must be allowed before and after the change. Throws <see cref="ErrorCode.Conflict"/>
    /// when it changed in between.
    /// </summary>
    Task UpdateAsync(object values, CancellationToken cancellationToken);

    /// <summary>Deletes the row. Needs <see cref="Privilege.Delete"/>.</summary>
    Task DeleteAsync(CancellationToken cancellationToken);

    /// <summary>Links another row through a relationship declared with <c>Links</c>.</summary>
    Task LinkAsync(string relationship, Guid id, CancellationToken cancellationToken);

    /// <summary>Removes a link through a relationship declared with <c>Links</c>. Succeeds when the link does not exist.</summary>
    Task UnlinkAsync(string relationship, Guid id, CancellationToken cancellationToken);
}

/// <summary>
/// The rows the originator may read. The result is always the handler's filter <b>and</b> the permission filter. Reading works
/// as described at <see cref="IRecord"/>.
/// </summary>
public interface IRecordList
{
    /// <summary>
    /// Reads one page. The query must be for the declared table and use only declared columns. Totals and aggregates are refused.
    /// </summary>
    Task<Page<T>> QueryAsync<T>(FetchQuery query, PageRequest page, CancellationToken cancellationToken) where T : class;

    /// <summary>Reads all rows, page after page. For jobs.</summary>
    IAsyncEnumerable<T> QueryAllAsync<T>(FetchQuery query, CancellationToken cancellationToken) where T : class;
}

/// <summary>
/// Creates rows of the declared table. Portaqor sets the lookups that permissions need and checks every new row. Values are
/// described at <see cref="IRecord"/>.
/// </summary>
public interface INewRecords
{
    /// <summary>Creates one row and returns its ID.</summary>
    Task<Guid> CreateAsync(object values, CancellationToken cancellationToken);

    /// <summary>Creates one row with an ID that the handler chose, such as <see cref="WorkContext.StepId"/>, and returns that ID.</summary>
    /// <remarks>
    /// When the row exists because the same job created it, that counts as done and nothing is changed. Any other row with this ID is a
    /// <see cref="ErrorCode.Conflict"/>, and so is every existing row outside a job.
    /// </remarks>
    Task<Guid> CreateAsync(Guid id, object values, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This implementation cannot create a row with a chosen ID.");

    /// <summary>Creates many rows with Dataverse's bulk messages. A failed row does not stop the others.</summary>
    /// <remarks>
    /// With an alternate key on a column that holds <see cref="StepContext.IdempotencyKey"/> and the row number, a step that was interrupted and runs
    /// again gets <c>conflict</c> for the rows it had already created. Count them as created.
    /// </remarks>
    Task<BulkResult> CreateManyAsync(IReadOnlyList<object> rows, CancellationToken cancellationToken);

    /// <summary>Creates many rows with chosen IDs. Each is treated as in <see cref="CreateAsync(Guid, object, CancellationToken)"/>.</summary>
    Task<BulkResult> CreateManyAsync(IReadOnlyList<RowCreate> rows, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This implementation cannot create rows with chosen IDs.");
}

/// <summary>
/// Dataverse with all rights of the application user and no permission check. Limits, retries and cancellation still apply.
/// Reading and values work as described at <see cref="IRecord"/>, without declared columns.
/// </summary>
public interface IDataverse
{
    /// <summary>Address of the environment, for Microsoft's SDK.</summary>
    Uri Url { get; }

    /// <summary>
    /// A token of the application user, for Microsoft's SDK. Calls made with it do not follow Portaqor's limits, retries,
    /// cancellation or logging.
    /// </summary>
    Task<string> GetTokenAsync(CancellationToken cancellationToken);

    /// <summary>Reads the columns that <typeparamref name="T"/> names, or returns null when the row does not exist.</summary>
    Task<T?> ReadAsync<T>(string table, Guid id, CancellationToken cancellationToken) where T : class;

    /// <summary>Reads the named columns, or returns null when the row does not exist.</summary>
    Task<Row?> ReadAsync(string table, Guid id, IReadOnlyList<string> columns, CancellationToken cancellationToken);

    /// <summary>Reads one page.</summary>
    Task<Page<T>> QueryAsync<T>(FetchQuery query, PageRequest page, CancellationToken cancellationToken) where T : class;

    /// <summary>Reads all rows, page after page.</summary>
    IAsyncEnumerable<T> QueryAllAsync<T>(FetchQuery query, CancellationToken cancellationToken) where T : class;

    /// <summary>Creates a row and returns its ID. It is not repeated when the answer is lost; see <see cref="UpsertAsync"/>.</summary>
    Task<Guid> CreateAsync(string table, object values, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a row with an ID that the handler chose, such as <see cref="WorkContext.StepId"/>, as
    /// <see cref="INewRecords.CreateAsync(Guid, object, CancellationToken)"/> does.
    /// </summary>
    Task<Guid> CreateAsync(string table, Guid id, object values, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This implementation cannot create a row with a chosen ID.");

    /// <summary>Updates an existing row. Never creates one.</summary>
    Task UpdateAsync(string table, Guid id, object values, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the row, or updates it when one with the same key exists, so it can safely be repeated. Returns its ID.
    /// </summary>
    /// <param name="table">Logical name of the table.</param>
    /// <param name="key">Columns of an alternate key. <paramref name="values"/> must contain them.</param>
    /// <param name="values">The values.</param>
    /// <param name="cancellationToken">Ends with the call.</param>
    Task<Guid> UpsertAsync(string table, IReadOnlyList<string> key, object values, CancellationToken cancellationToken);

    /// <summary>Deletes a row. Succeeds when it does not exist.</summary>
    Task DeleteAsync(string table, Guid id, CancellationToken cancellationToken);

    /// <summary>Links two rows through a relationship.</summary>
    Task LinkAsync(RowReference row, string relationship, RowReference other, CancellationToken cancellationToken);

    /// <summary>Removes a link. Succeeds when it does not exist.</summary>
    Task UnlinkAsync(RowReference row, string relationship, RowReference other, CancellationToken cancellationToken);

    /// <summary>
    /// Calls an unbound Dataverse action or custom API and returns its answer. It is not repeated when the answer is lost.
    /// </summary>
    /// <param name="message">Name of the action, such as <c>smp_CloseOrder</c>.</param>
    /// <param name="parameters">An object or dictionary with the parameters, named as Dataverse names them, or null.</param>
    /// <param name="cancellationToken">Ends with the call.</param>
    /// <typeparam name="TResult">Type of the answer, read as JSON. <see cref="None"/> ignores it.</typeparam>
    Task<TResult> ExecuteAsync<TResult>(string message, object? parameters, CancellationToken cancellationToken) where TResult : class;

    /// <summary>Creates many rows with Dataverse's bulk messages. A failed row does not stop the others.</summary>
    Task<BulkResult> CreateManyAsync(string table, IReadOnlyList<object> rows, CancellationToken cancellationToken);

    /// <summary>Creates many rows with chosen IDs. Each is treated as in <see cref="CreateAsync(string, Guid, object, CancellationToken)"/>.</summary>
    Task<BulkResult> CreateManyAsync(string table, IReadOnlyList<RowCreate> rows, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This implementation cannot create rows with chosen IDs.");

    /// <summary>Updates many rows with Dataverse's bulk messages. A failed row does not stop the others.</summary>
    Task<BulkResult> UpdateManyAsync(string table, IReadOnlyList<RowUpdate> rows, CancellationToken cancellationToken);

    /// <summary>Creates or updates many rows by key, like <see cref="UpsertAsync"/>. A failed row does not stop the others.</summary>
    Task<BulkResult> UpsertManyAsync(string table, IReadOnlyList<string> key, IReadOnlyList<object> rows, CancellationToken cancellationToken);
}

/// <summary>A row with its table.</summary>
/// <param name="Table">Logical name of the table.</param>
/// <param name="Id">ID of the row.</param>
public readonly record struct RowReference(string Table, Guid Id);

/// <summary>A new row with an ID that the handler chose.</summary>
/// <param name="Id">ID of the row, such as <see cref="WorkContext.StepId"/>. Not from a page.</param>
/// <param name="Values">The values.</param>
public sealed record RowCreate(Guid Id, object Values);

/// <summary>New values for one row.</summary>
/// <param name="Id">ID of the row.</param>
/// <param name="Values">The values.</param>
public sealed record RowUpdate(Guid Id, object Values);

/// <summary>Result of a bulk write.</summary>
/// <param name="Ids">For each row in the order given, its ID, or null when it failed.</param>
/// <param name="Failures">The failed rows.</param>
public sealed record BulkResult(IReadOnlyList<Guid?> Ids, IReadOnlyList<ItemFailure> Failures);

/// <summary>Which page of a list to read.</summary>
/// <param name="Token">
/// <see cref="Page{T}.NextToken"/> of the page before, or null for the first. It is signed, and works only for the same
/// originator, operation and query.
/// </param>
/// <param name="Size">Rows on a page, at most 500.</param>
public sealed record PageRequest(string? Token = null, int Size = 50);

/// <summary>One page of a list.</summary>
/// <param name="Items">The rows.</param>
/// <param name="NextToken">Token of the next page, or null after the last one.</param>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextToken);
