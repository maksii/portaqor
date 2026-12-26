using Portaqor;

namespace CrashHost;

public sealed record Guess(string Number, string Postcode);

/// <summary>For a test of the limits that several programs count together.</summary>
internal static class Limits
{
    public static void Add(PortaqorBuilder p)
    {
        p.Operation<Guess, None>("case.guess").WithoutRecord("test").Allow(Rule.Custom<Wrong>())
            .Public(new PublicLimits(BodyKb: 4, Seconds: 30, PerAddressPerMinute: 1000, PerReferencePerHour: 10), input => input.Number)
            .ReadOnly().Handle((_, _, _) => Task.FromResult(None.Value));
        p.Operation<Guess, None>("case.find").WithoutRecord("test").Allow(Rule.Custom<Wrong>())
            .Public(new PublicLimits(BodyKb: 4, Seconds: 30, PerAddressPerMinute: 10, PerReferencePerHour: 1000), input => input.Number)
            .ReadOnly().Handle((_, _, _) => Task.FromResult(None.Value));
        p.Job<Guess, None>("case.wait").WithoutRecord("test").Allow(Rule.SignedIn()).StartableByPages().Handle((_, _, _) => Task.FromResult(None.Value));
    }

    /// <summary>Every guess is wrong. An answer "denied" therefore says that the rule was asked.</summary>
    public sealed class Wrong : IAccessEvaluator
    {
        public Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(AccessAnswer.Deny("Wrong."));
    }
}
