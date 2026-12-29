using Portaqor.Configuration;

namespace Portaqor.Threshold;

/// <summary>
/// The user that Power Pages made for a contact, on a site with enhanced authorization. Only <see cref="MappedUserDirectory"/> makes one, from the
/// mapping row of the contact, so no handler, request or setting can name one.
/// </summary>
internal sealed record MappedUser
{
    private MappedUser(Guid id) => Id = id;

    public Guid Id { get; }

    /// <summary>An empty ID throws: with an empty caller header Dataverse would run the request as the application.</summary>
    public static MappedUser Of(Guid id) => id == Guid.Empty ? throw new InvalidOperationException("The mapped user has no ID. Nothing was sent.") : new(id);
}

/// <summary>
/// One way in which a rule can allow rows: what goes into the query, as whom it is asked, and what the application asks beside it. Without a user the
/// query is asked as the application, and <see cref="Beside"/> says nothing.
/// </summary>
internal readonly record struct RowWay(MappedUser? As, RowPredicate Where, RowPredicate Beside)
{
    public static RowWay Application(RowPredicate where) => new(null, where, RowPredicate.Everything);

    /// <summary>Both together, for checks that are evaluated in memory or with questions of the application.</summary>
    public RowPredicate All => RowPredicate.AllOf(Where, Beside);
}

/// <summary>
/// To which rows Dataverse is asked, and as whom. Every method of <see cref="Tether.IDataverseConnection"/> needs one, so a forgotten filter does not
/// compile.
/// </summary>
internal abstract record RowAccess
{
    private RowAccess() { }

    /// <summary>
    /// No row. A list is then empty and everything else is denied, both without a request.
    /// </summary>
    /// <param name="Reason">For logs and explanations, never for the page.</param>
    internal sealed record Refused(string Reason) : RowAccess;

    /// <summary>Dataverse is asked with a filter that Portaqor adds.</summary>
    internal abstract record Filtered : RowAccess
    {
        private protected Filtered(RowPredicate where) => Where = where is RowPredicate.NoRow
            ? throw new ArgumentException("No row is allowed: use Refused.", nameof(where))
            : where;

        /// <summary>Never <see cref="RowPredicate.Nothing"/>.</summary>
        public RowPredicate Where { get; private protected init; }

        /// <summary>The same access to fewer rows.</summary>
        public Filtered And(RowPredicate more) => this with { Where = RowPredicate.AllOf(Where, more) };
    }

    /// <summary>As the application user, so the filter is all that limits the rows.</summary>
    internal sealed record Application : Filtered
    {
        public Application(RowPredicate where)
            : base(where)
        {
        }
    }

    /// <summary>
    /// As the user of the contact: Dataverse applies the privileges, record filters and column security of that user, and the filter holds the table
    /// permissions as well.
    /// </summary>
    internal sealed record Mapped : Filtered
    {
        public Mapped(MappedUser user, RowPredicate where, RowPredicate beside)
            : base(where)
        {
            User = user;
            Beside = beside is RowPredicate.NoRow ? throw new ArgumentException("No row is allowed: use Refused.", nameof(beside)) : beside;
        }

        public MappedUser User { get; }

        /// <summary>
        /// What other parts of the rule demand of the row through tables that the user may not be able to read. The application asks it before the
        /// row is read. <see cref="RowPredicate.Everything"/> for a list.
        /// </summary>
        public RowPredicate Beside { get; }
    }
}

/// <summary>A row that passed a check. It is good for one write.</summary>
/// <remarks>
/// <c>Values</c>: The declared columns, and what the check itself needed.<br/>
/// <c>ETag</c>: For <c>If-Match</c>. Opaque.<br/>
/// <c>CheckedAt</c>: <see cref="TimeProvider.GetTimestamp"/> from before the request.<br/>
/// <c>Access</c>: Used again for the write.
/// </remarks>
internal sealed record CheckedRow(string Table, Guid Id, string ETag, Row Values, long CheckedAt, RowAccess Access);

/// <summary>An update that passed. Only <see cref="IAccessControl"/> makes one, and Files for a note under a rule of the consumer.</summary>
/// <param name="Row">With the version to send.</param>
/// <param name="Values">By column, without lookups that did not change, with the stamp of the originator.</param>
internal sealed record CheckedUpdate(CheckedRow Row, IReadOnlyDictionary<string, object?> Values);

/// <summary>A new row that passed. Only <see cref="IAccessControl"/> makes one, and Files for a note under a rule of the consumer.</summary>
/// <remarks>
/// <c>Id</c>: Made by Portaqor, unless the handler chose one.<br/>
/// <c>Values</c>: By column, with the parent, the contact or account lookup and the stamp of the originator.<br/>
/// <c>Access</c>: As whom it is created.<br/>
/// <c>IsChosen</c>: The handler chose the ID.
/// </remarks>
internal sealed record CheckedCreate(string Table, Guid Id, IReadOnlyDictionary<string, object?> Values, RowAccess Access, bool IsChosen = false);

/// <summary>The answer for one row of several. Exactly one member is set.</summary>
internal readonly record struct CreateAnswer(CheckedCreate? Create, PortaqorException? Refusal);

/// <summary>A link between two rows that passed, for linking and unlinking.</summary>
internal sealed record CheckedLink(CheckedRow Row, string Relationship, RowReference Other);
