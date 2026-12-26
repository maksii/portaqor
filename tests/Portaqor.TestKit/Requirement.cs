using System.Diagnostics.CodeAnalysis;
using Xunit;

namespace Portaqor.TestKit;

/// <summary>What a test needs from the machine. A missing thing skips the test with a reason, except where skipping is forbidden.</summary>
public static class Requirement
{
    /// <summary>Set this environment variable to 1 in continuous integration. A missing requirement is then a failure and not a skipped test.</summary>
    public const string NoSkip = "PORTAQOR_TESTS_NO_SKIP";

    /// <summary>Skips the current test, or fails it when <see cref="NoSkip"/> is set.</summary>
    [DoesNotReturn]
    public static void Missing(string reason)
    {
        if (Environment.GetEnvironmentVariable(NoSkip) == "1") Assert.Fail($"{reason} Skipping is forbidden by {NoSkip}.");
        Assert.Skip(reason);
        throw new UnreachableException();
    }

    private sealed class UnreachableException : Exception;
}
