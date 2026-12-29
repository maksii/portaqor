using System.Collections.Concurrent;
using Portaqor.Storage;
using Portaqor.Traverse;

namespace Portaqor.Testing;

/// <summary>What the instances of one test host share. It goes with the first of them.</summary>
internal sealed record TestEnvironment(
    Action<PortaqorBuilder> Register, PortaqorTestOptions Options, FakeDataverse Dataverse, PowerPagesSite Site, FakePortal Portal, TestDatabases Databases, string Connection, string Folder)
{
    private readonly Dictionary<PortalKey, string> _certificates = [];

    /// <summary>Instances starting together share the file for their key. A rotation leaves earlier files alone.</summary>
    public string CertificatePath()
    {
        lock (_certificates)
        {
            var key = Portal.Key;
            if (_certificates.TryGetValue(key, out var existing)) return existing;
            var path = Path.Combine(Folder, $"portal-{_certificates.Count}.pem");
            File.WriteAllText(path, key.CertificatePem());
            _certificates.Add(key, path);
            return path;
        }
    }

    /// <summary>The first instance.</summary>
    public PortaqorTestHost? Owner { get; set; }

    /// <summary>Those that run.</summary>
    public List<PortaqorTestHost> Instances { get; } = [];

    /// <summary>Names of steps after which the worker is lost, once each.</summary>
    public ConcurrentDictionary<string, bool> LostAfter { get; } = new(StringComparer.Ordinal);

    /// <summary>All instances have the same times, so that a step is noticed wherever it runs.</summary>
    public EngineTimes Times()
    {
        return new EngineTimes { StepStored = StepStoredAsync };

        async Task StepStoredAsync(JobLease lease, string step)
        {
            if (LostAfter.TryRemove(step, out _)) await LoseAsync(lease.JobId, CancellationToken.None);
        }
    }

    /// <returns>False when no instance runs the job now.</returns>
    public async Task<bool> LoseAsync(Guid job, CancellationToken cancellationToken)
    {
        PortaqorTestHost[] instances;
        lock (Instances) instances = [.. Instances];
        foreach (var instance in instances)
            if (await instance.Engine.LoseAsync(job, stepBack: instances.Length > 1, cancellationToken)) return true;
        return false;
    }

    public async Task RemoveAsync()
    {
        await Dataverse.DisposeAsync();
        await Portal.DisposeAsync();
        await Databases.DropAsync(Connection);
        Directory.Delete(Folder, recursive: true);
    }
}
