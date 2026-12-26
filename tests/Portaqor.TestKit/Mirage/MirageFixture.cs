using System.ComponentModel;
using System.Diagnostics;
using Xunit;

namespace Portaqor.TestKit;

/// <summary>
/// The simulated environment that all tests of an assembly share. It starts with its first use. A test is skipped with a reason when Node or Paqvilo is
/// missing.
/// <para>Register it once: <c>[assembly: AssemblyFixture(typeof(MirageFixture))]</c>, and take it as a constructor parameter. All tests that
/// use it belong in one collection, and a test that changes something calls <see cref="MirageEnvironment.ResetAsync"/> at its end.</para>
/// </summary>
public class MirageFixture : IAsyncLifetime
{
    private readonly Lazy<Task<(MirageEnvironment? Environment, string Reason)>> _environment;

    /// <summary>Creates the fixture. Nothing starts yet.</summary>
    public MirageFixture() => _environment = new(StartAsync);

    /// <summary>Organizations to start. A test project can override it with <c>main</c> to start faster.</summary>
    protected virtual string Organizations => "main,second";

    /// <summary>How long record filters stay as they were after a change, see <see cref="MirageEnvironment.StartAsync"/>. A test project can override it.</summary>
    protected virtual int RecordFilterDelaySeconds => 0;

    /// <summary>The running environment. Skips the test when it cannot run on this machine.</summary>
    public async Task<MirageEnvironment> EnvironmentAsync()
    {
        var (environment, reason) = await _environment.Value;
        if (environment is null) Requirement.Missing(reason);
        return environment;
    }

    private async Task<(MirageEnvironment?, string)> StartAsync()
    {
        if (MirageEnvironment.FindPaqvilo() is not { } paqvilo)
            return (null, "Paqvilo was not found. docs/guides/paqvilo.md says how to get it, or set PORTAQOR_PAQVILO to the path of its bin/paqvilo.mjs.");
        try
        {
            var version = await Process.RunAndCaptureTextAsync("node", ["--version"]);
            if (version.ExitStatus.ExitCode != 0) return (null, "Node does not work on this machine.");
        }
        catch (Win32Exception)
        {
            return (null, "Node is not installed.");
        }
        return (await MirageEnvironment.StartAsync(paqvilo, Organizations, recordFilterDelaySeconds: RecordFilterDelaySeconds), "");
    }

    /// <inheritdoc />
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // A failed start has cleaned up after itself, and the test has already reported it.
        if (_environment.IsValueCreated && !_environment.Value.IsFaulted && (await _environment.Value).Environment is { } environment) await environment.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
