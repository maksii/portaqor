using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Portaqor.Testing;

/// <summary>What a <see cref="PortaqorTestHost"/> gets beside the registrations.</summary>
public sealed record PortaqorTestOptions
{
    /// <summary>
    /// Adds the tables, permissions and people before the start. The host checks then that the tables and columns of the registrations exist, so
    /// tables cannot be added later. Rows, roles and people can.
    /// </summary>
    public Action<FakeDataverse, PowerPagesSite> Prepare { get; init; } = (_, _) => { };

    /// <summary>Added last to the settings, so they win. Null removes a value.</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    /// <summary>Runs after all registrations of the product, so a service that is added here replaces another one.</summary>
    public Action<IServiceCollection> Services { get; init; } = _ => { };

    /// <summary>What the application maps beside Portaqor.</summary>
    public Action<WebApplication> Map { get; init; } = _ => { };

    /// <summary>
    /// Where PostgreSQL is. A connection string names a server on which the user may create databases. The path of a folder with the programs of
    /// PostgreSQL, or the name of an image for Docker, starts a temporary server. Default: the environment variable
    /// <c>PORTAQOR_TESTING_POSTGRES</c> with one of these, then installed programs, then Docker.
    /// </summary>
    public string? Postgres { get; init; }

    /// <summary>How the site stores its roles and permissions.</summary>
    public DataModel DataModel { get; init; } = DataModel.Standard;
}
