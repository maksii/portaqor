using Microsoft.Extensions.DependencyInjection;

namespace Portaqor.Testing;

/// <summary>What an <see cref="EngineDouble"/> gets beside the registrations.</summary>
public sealed record EngineDoubleOptions
{
    /// <summary>Added last, so a service that is added here replaces another one.</summary>
    public Action<IServiceCollection> Services { get; init; } = _ => { };

    /// <summary>Settings that the registrations need, such as the address of a service. Null removes a value.</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Answers the requests to the registered service with this name. Without it a request fails.</summary>
    public Func<string, HttpMessageHandler>? Service { get; init; }
}
