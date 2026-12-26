using System.Collections.Frozen;
using Portaqor.Calls;

namespace Portaqor.Traverse;

/// <summary>All types of work that this build can run.</summary>
internal sealed class WorkCatalog(IEnumerable<IWorkSource> sources)
{
    /// <summary>By name. Two sources with one name are a mistake in Portaqor and stop the start.</summary>
    public FrozenDictionary<string, WorkType> Types { get; } = sources.SelectMany(source => source.Types)
        .GroupBy(type => type.Name, StringComparer.Ordinal).ToFrozenDictionary(types => types.Key, types => types.Single(), StringComparer.Ordinal);

    /// <summary>Name of the work for logs and the audit. Portaqor's own types have a colon, and their name says what they are.</summary>
    public static string Label(string type) => type.Contains(':', StringComparison.Ordinal) ? type : $"job {type}";
}
