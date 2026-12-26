using System.Diagnostics;
using Xunit;

namespace Portaqor.TestKit;

/// <summary>Waits for something that happens in the background, instead of a fixed sleep.</summary>
public static class Eventually
{
    private static readonly TimeSpan Usual = TimeSpan.FromSeconds(15);

    /// <summary>Waits until a condition is true. Fails with <paramref name="what"/> after the deadline.</summary>
    public static Task TrueAsync(Func<bool> condition, TimeSpan? within = null, string what = "the condition") =>
        TrueAsync(() => Task.FromResult(condition()), within, what);

    /// <summary>Waits until a condition is true. Fails with <paramref name="what"/> after the deadline.</summary>
    public static async Task TrueAsync(Func<Task<bool>> condition, TimeSpan? within = null, string what = "the condition")
    {
        var watch = Stopwatch.StartNew();
        for (var wait = 5; !await condition(); wait = Math.Min(wait * 2, 200))
        {
            if (watch.Elapsed > (within ?? Usual)) Assert.Fail($"Waited {watch.Elapsed.TotalSeconds:0.0} s in vain for {what}.");
            await Task.Delay(wait);
        }
    }

    /// <summary>Repeats checks until they pass. After the deadline the last failure is thrown, so the message says what was wrong.</summary>
    public static async Task PassesAsync(Func<Task> check, TimeSpan? within = null)
    {
        var watch = Stopwatch.StartNew();
        for (var wait = 5; ; wait = Math.Min(wait * 2, 200))
        {
            try
            {
                await check();
                return;
            }
            catch (Exception) when (watch.Elapsed <= (within ?? Usual))
            {
                await Task.Delay(wait);
            }
        }
    }

    /// <summary>Repeats checks until they pass. After the deadline the last failure is thrown.</summary>
    public static Task PassesAsync(Action check, TimeSpan? within = null) => PassesAsync(() =>
    {
        check();
        return Task.CompletedTask;
    }, within);

    /// <summary>Checks that a condition stays true for the whole time, for "nothing happens" tests.</summary>
    public static async Task StaysTrueAsync(Func<bool> condition, TimeSpan during, string what = "the condition")
    {
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < during; await Task.Delay(20))
            if (!condition()) Assert.Fail($"{what} ended after {watch.Elapsed.TotalSeconds:0.0} s.");
    }
}
