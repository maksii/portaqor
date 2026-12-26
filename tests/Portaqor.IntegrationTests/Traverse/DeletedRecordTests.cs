using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Traverse;

/// <summary>A job that has deleted its own record is still checked for everything that does not need the record.</summary>
public sealed class DeletedRecordTests(PostgresFixture postgres)
{
    private static readonly Guid Ada = Guid.NewGuid();

    public static TheoryData<string, string> Cases => new()
    {
        { "nothing", "succeeded" },
        { "role", "denied" },
        { "contact", "denied" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Roles_and_the_contact_are_still_checked(string lost, string state)
    {
        var deleted = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        await using var lab = await JobLab.CreateAsync(postgres, p => p.Job<RowInput, Answer>("purge").OnRecord("smp_case", input => input.Id, Privilege.Delete)
            .Allow(Rule.All(Rule.Roles("Agent"), Rule.Baseline())).Handle(async (c, input, cancellationToken) =>
            {
                c.Call.MarkDeleted("smp_case", input.Id);
                // Nobody may use the row any more, as after a real deletion.
                deleted.TrySetResult();
                await go.Task.WaitAsync(cancellationToken);
                return new Answer("done");
            }));
        var instance = await lab.StartAsync();
        lab.Access.Roles(Ada, "customers", "Agent");
        var row = Guid.NewGuid();
        var job = await instance.StartJobAsync("purge", new RowInput(row), instance.Call(Ada), start => start with { Record = new RowReference("smp_case", row) });
        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(30), JobLab.Token);
        lab.Access.RefusedRows[row] = true;

        if (lost == "role") lab.Access.Roles(Ada, "customers");
        if (lost == "contact") lab.Access.Inactive[Ada] = true;
        // Several checks of the access.
        var asked = lab.Access.Asked.Count;
        await Eventually.PassesAsync(async () => Assert.True(lab.Access.Asked.Count >= asked + 3 || await lab.StateAsync(job) != "running"));
        go.TrySetResult();

        await lab.WaitForAsync(job, state);
    }
}
