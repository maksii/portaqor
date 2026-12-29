namespace Portaqor.Tests;

public sealed class RetentionRegistrationTests
{
    [Fact]
    public void Retention_tasks_need_a_unique_name_and_a_usable_interval()
    {
        static Task<bool> Run(IServiceProvider services, CancellationToken token) => Task.FromResult(false);
        var every = TimeSpan.FromMinutes(1);
        Assert.Empty(TestModel.Create(p => p.Retention("locks", every, Run).Retention("archive", every, Run)).Problems);
        Assert.Contains("not a valid name", TestModel.OneProblem(p => p.Retention("Bad Task", every, Run)), StringComparison.Ordinal);
        Assert.Contains("registered 2 times", TestModel.OneProblem(p => p.Retention("locks", every, Run).Retention("locks", every, Run)), StringComparison.Ordinal);
        foreach (var interval in new[] { TimeSpan.MinValue, TimeSpan.Zero, TimeSpan.FromTicks(1), TimeSpan.MaxValue })
            Assert.Contains("interval", TestModel.OneProblem(p => p.Retention("locks", interval, Run)), StringComparison.Ordinal);
        Assert.Throws<ArgumentNullException>(() => TestModel.Create(p => p.Retention("locks", every, null!)));
    }
}
