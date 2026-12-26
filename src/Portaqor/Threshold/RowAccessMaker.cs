using Portaqor.Definitions;

namespace Portaqor.Threshold;

/// <summary>Makes the access to rows out of a predicate.</summary>
internal sealed class RowAccessMaker(QueryPlanner planner)
{
    /// <summary>The access, or a reason to refuse. <c>way</c> allows at least one row.</summary>
    /// <remarks><c>links</c>, <c>conditions</c>: What must stay free for the query of the consumer.</remarks>
    public async ValueTask<(RowAccess? Access, string? Refusal)> MakeAsync(
        Caller caller, string table, RowWay way, int links, int conditions, CancellationToken cancellationToken)
    {
        var (where, beside) = (way.Where, way.Beside);
        // Without joins it needs no question of its own.
        if (beside.CountLinks() == 0) (where, beside) = (RowPredicate.AllOf(where, beside), RowPredicate.Everything);
        (where, var refusal) = await planner.FitAsync(caller.Environment, table, where, links, conditions, caller.Purpose, cancellationToken);
        if (refusal is null && beside is not RowPredicate.EveryRow) (beside, refusal) = await planner.FitAsync(caller.Environment, table, beside, 0, 1, caller.Purpose, cancellationToken);
        if (refusal is not null) return (null, refusal);
        if (where is RowPredicate.NoRow || beside is RowPredicate.NoRow) return (new RowAccess.Refused("No row fits the rules."), null);
        return (way.As is { } user ? new RowAccess.Mapped(user, where, beside) : new RowAccess.Application(where), null);
    }

    /// <summary>Whether a row that was read with this access is one that the way allows, read as the same caller.</summary>
    public static bool Covers(RowAccess access, RowWay way) => access switch
    {
        RowAccess.Application application => way.As is null && application.Where.Implies(way.All),
        RowAccess.Mapped mapped => way.As == mapped.User && RowPredicate.AllOf(mapped.Where, mapped.Beside).Implies(way.All),
        _ => false,
    };
}
