using Portaqor.Configuration;

namespace Portaqor.Storage;

/// <summary>This process. <see cref="InstanceService"/> writes its row.</summary>
internal sealed class Instance(PortaqorSettings settings) : IInstance
{
    private int _livingSlots = settings.Workers.Count;
    private volatile IReadOnlyList<string> _silentScopes = [];

    public Guid Id { get; } = Guid.CreateVersion7();

    public int LivingSlots
    {
        get => Volatile.Read(ref _livingSlots);
        internal set => Volatile.Write(ref _livingSlots, value);
    }

    public IReadOnlyList<string> SilentScopes
    {
        get => _silentScopes;
        internal set => _silentScopes = value;
    }
}
