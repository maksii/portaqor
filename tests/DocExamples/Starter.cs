using Portaqor;

namespace DocExamples;

/// <summary>
/// Not part of any document: a page call that starts a job of the reference that only handlers can start, so that DocExampleRunTests can run it.
/// </summary>
internal static class Starter
{
    public static void Add(PortaqorBuilder portaqor) => portaqor.Operation<Contracts.SendOrder, Guid>("test.send")
        .WithoutRecord("Starts the job for a test.")
        .Allow(Rule.SignedIn())
        .Handle((context, input, cancel) => context.Jobs.StartAsync("order.send", input, cancel));
}
