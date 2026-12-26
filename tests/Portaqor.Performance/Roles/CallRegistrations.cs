namespace Portaqor.Performance.Roles;

/// <summary>What the scenarios of page and public calls add to the host: a public lookup and a call of a slow outside service.</summary>
internal static class CallRegistrations
{
    public static void Register(PortaqorBuilder p, Func<CancellationToken, Task> slowAsync)
    {
        // A visitor may read a row when he knows its name, so the custom rule asks Dataverse as the application, as the sample does.
        p.Operation<LookupInput, LookupView>("lookup").OnRecord(World.Table, Privilege.Read).Allow(Rule.Custom<NameKnown>())
            .Public(new PublicLimits(BodyKb: 4, Seconds: 10, PerAddressPerMinute: 600, PerReferencePerHour: 1_000_000), input => input.Name)
            .Reads("perf_name").ReadOnly().Handle(async (context, _, cancellationToken) =>
            {
                await slowAsync(cancellationToken);
                var row = await context.Record.ReadAsync<NameRow>(cancellationToken);
                return new LookupView(row.Name);
            });

        // The same public call without Dataverse, to see what visitors cost by themselves.
        p.Operation<LookupInput, LookupView>("hello").WithoutRecord("load").Allow(Rule.Custom<Everybody>())
            .Public(new PublicLimits(BodyKb: 4, Seconds: 10, PerAddressPerMinute: 600, PerReferencePerHour: 1_000_000), input => input.Name)
            .ReadOnly().Handle(async (_, input, cancellationToken) =>
            {
                await slowAsync(cancellationToken);
                return new LookupView(input.Name);
            });

        p.Service("slow", ServiceSignIn.None());
        // Longer than the service takes, so the calls that got a place end well.
        p.Operation<PriceInput, PriceView>("price").WithoutRecord("load").Allow(Rule.SignedIn()).ReadOnly().TimeLimit(TimeSpan.FromSeconds(50)).Handle(async (context, _, cancellationToken) =>
        {
            await slowAsync(cancellationToken);
            return new PriceView(await context.Service("slow").GetStringAsync("price", cancellationToken));
        });
    }
}

/// <summary>Allows the one row of that name.</summary>
internal sealed class NameKnown : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        var name = ((LookupInput)question.Input!).Name;
        var query = FetchQuery.From(World.Table).Select("perf_itemid").Where("perf_name", Comparison.Equal, name);
        var found = await question.AsApplication("find the row of a visitor").QueryAsync<Row>(query, new PageRequest(Size: 2), cancellationToken);
        return found.Items is [var only] ? AccessAnswer.AllowOnly(only.Id) : AccessAnswer.Deny("No single row has this name.");
    }
}

/// <summary>Allows every call and asks nobody.</summary>
internal sealed class Everybody : IAccessEvaluator
{
    public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Allow());
}

internal sealed record LookupInput(string Name);

internal sealed record LookupView(string Name);

internal sealed record PriceInput;

internal sealed record PriceView(string Price);
