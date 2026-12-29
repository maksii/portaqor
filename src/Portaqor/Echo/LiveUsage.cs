using Portaqor.Hosting;

namespace Portaqor.Echo;

/// <summary>The open streams of one instance.</summary>
internal sealed record LiveUsage(int Total, int Limit, bool Delayed, IReadOnlyList<SiteUsage> Sites);

/// <param name="Environment">Name of the environment.</param>
/// <param name="Site">Name of the site.</param>
/// <param name="Streams">Open streams.</param>
/// <param name="Contacts">Signed-in people among them, each once.</param>
internal sealed record SiteUsage(string Environment, string Site, int Streams, int Contacts);

/// <summary>Tells the other instances about the streams of this one.</summary>
internal sealed class LiveActivity(LiveStreams streams) : IInstanceActivity
{
    public string Name => "live";

    public object? Read() => streams.Usage();
}
