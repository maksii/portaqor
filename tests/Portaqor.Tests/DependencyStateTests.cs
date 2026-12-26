using Microsoft.Extensions.Time.Testing;
using Portaqor.Hosting;

namespace Portaqor.Tests;

/// <summary>Anybody can ask for these states, as often as they like.</summary>
public sealed class DependencyStateTests
{
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task Many_callers_cost_one_question()
    {
        var asked = 0;
        var go = new TaskCompletionSource<bool>();
        var states = new DependencyStates([new Dependency("a", _ => { asked++; return go.Task; })], _time);

        var callers = Enumerable.Range(0, 100).Select(_ => states.AskAsync()).ToList();
        go.SetResult(true);
        await Task.WhenAll(callers);
        Assert.True((await states.AskAsync())["a"]);
        Assert.Equal(1, asked);

        _time.Advance(TimeSpan.FromSeconds(2));
        await states.AskAsync();
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task No_answer_within_five_seconds_is_a_no_and_says_nothing_about_the_others()
    {
        var states = new DependencyStates(
        [
            new Dependency("silent", _ => new TaskCompletionSource<bool>().Task), new Dependency("broken", _ => throw new InvalidOperationException()),
            new Dependency("good", _ => Task.FromResult(true)),
        ], _time);

        var asking = states.AskAsync();
        Assert.False(asking.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal([("broken", false), ("good", true), ("silent", false)], (await asking.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Select(state => (state.Key, state.Value)));
    }

    private sealed class Dependency(string name, Func<CancellationToken, Task<bool>> ask) : IDependencyHealth
    {
        public string Name => name;

        public IReadOnlyDictionary<string, long> Usage { get; } = new Dictionary<string, long>();

        public async ValueTask<bool> IsAvailableAsync(CancellationToken cancellationToken) => await ask(cancellationToken);
    }
}
