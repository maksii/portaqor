using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using Npgsql;
using Portaqor.Calls;
using Portaqor.Storage;

namespace Portaqor.IntegrationTests.PageCalls;

public sealed record Save(Guid Id, [property: StringLength(100)] string Text, string? Version = null);

public sealed record Saved(string Text, int Run);

public sealed record Question(string Text);

/// <summary>
/// The operations of these tests. A handler writes one row into the table <c>effect</c> with the result of its call, which shows whether both are
/// stored together, and counts its writes to other systems itself.
/// </summary>
internal sealed class Cases
{
    private int _runs;
    private int _writes;

    /// <summary>How often a handler began.</summary>
    public int Runs => _runs;

    /// <summary>Changes in "Dataverse", which nobody can take back.</summary>
    public int Writes => _writes;

    /// <summary>What the handler of <c>case.save</c> does after its write. Its answer is the text of the result.</summary>
    public Func<PortaqorContext, Save, CancellationToken, Task<string>> Work { get; set; } = static (_, input, _) => Task.FromResult(input.Text);

    /// <summary>False: the handler fails before it has changed anything.</summary>
    public bool DoesWrite { get; set; } = true;

    public Func<PortaqorContext, CancellationToken, Task<string>> Ask { get; set; } = static (_, _) => Task.FromResult("answer");

    public ConcurrentQueue<string> Received { get; } = new();

    public void Register(PortaqorBuilder p)
    {
        p.Operation<Save, Saved>("case.save").OnRecord("smp_case", input => input.Id, Privilege.Write).Allow(Rule.Baseline()).Writes("smp_text").ExpectsVersion(input => input.Version)
            .Logs(input => new { input.Id }).Handle(SaveAsync);
        p.Operation<Save, Saved>("case.audited").OnRecord("smp_case", input => input.Id, Privilege.Write).Allow(Rule.Baseline()).Writes("smp_text").RequireAudit().Handle(SaveAsync);
        p.Operation<Save, Saved>("case.quick").OnRecord("smp_case", input => input.Id, Privilege.Write).Allow(Rule.Baseline()).Writes("smp_text").TimeLimit(TimeSpan.FromSeconds(1)).Handle(SaveAsync);
        p.Operation<Save, Saved>("case.peek").OnRecord("smp_case", input => input.Id, Privilege.Write).Allow(Rule.Baseline()).Writes("smp_text").DiscardResult().Handle(SaveAsync);
        p.Operation<Save, None>("case.delete").OnRecord("smp_case", input => input.Id, Privilege.Delete).Allow(Rule.Baseline()).Handle((context, input, _) =>
        {
            context.Call.Effects.Begin("deletion");
            Interlocked.Increment(ref _writes);
            context.Call.MarkDeleted("smp_case", input.Id);
            return Task.FromResult(None.Value);
        });
        p.Operation<Question, Saved>("ask").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().TimeLimit(TimeSpan.FromSeconds(1)).Handle(AskAsync);
        p.Operation<Question, Saved>("ask.audited").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().RequireAudit().Handle(AskAsync);
        p.Operation<Question, None>("upload").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(1, ".txt").Handle(async (context, _, cancellationToken) =>
        {
            Interlocked.Increment(ref _runs);
            await using var content = await context.File.OpenReadAsync(cancellationToken);
            using var text = new StreamReader(content);
            Received.Enqueue(await text.ReadToEndAsync(cancellationToken));
            context.Call.Effects.Begin("upload");
            return None.Value;
        });
        p.Operation<Question, OutgoingFile>("download").WithoutRecord("test").Allow(Rule.SignedIn()).ReadOnly().Handle((_, input, _) =>
            Task.FromResult(new OutgoingFile(input.Text, "text/html", new MemoryStream("<script>alert(1)</script>"u8.ToArray()))));
    }

    /// <summary>The table for the effects. Call it once for each database.</summary>
    public static async Task CreateTableAsync(PageWorld world)
    {
        await using var source = NpgsqlDataSource.Create(world.First.Database);
        await using var command = source.CreateCommand("CREATE TABLE public.effect (text text NOT NULL)");
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private async Task<Saved> SaveAsync(RecordContext context, Save input, CancellationToken cancellationToken)
    {
        var run = Interlocked.Increment(ref _runs);
        if (DoesWrite)
        {
            context.Call.Effects.Begin("update");
            Interlocked.Increment(ref _writes);
        }

        var text = await Work(context, input, cancellationToken);
        await context.Call.SaveAsync("effect", work => work.Add(WorkPhase.Write, "INSERT INTO public.effect VALUES ($1)", [new NpgsqlParameter<string> { TypedValue = input.Text }]), cancellationToken);
        return new Saved(text, run);
    }

    private async Task<Saved> AskAsync(OperationContext context, Question input, CancellationToken cancellationToken) =>
        new(await Ask(context, cancellationToken), Interlocked.Increment(ref _runs));
}
