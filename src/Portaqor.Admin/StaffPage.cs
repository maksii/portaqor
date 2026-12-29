using Microsoft.AspNetCore.Http;
using Portaqor.Configuration;

namespace Portaqor.Admin;

/// <summary>One page of the staff site. Registered in DI as a singleton and mapped by <see cref="AdminEndpoints"/>.</summary>
internal abstract class StaffPage
{
    /// <summary>Below <c>/admin</c>, as a route pattern.</summary>
    public abstract string Path { get; }

    /// <summary>Use the route pattern, never the incoming URL or query string, to decide what a viewer may see.</summary>
    internal static string NameOf(string pattern) => pattern switch
    {
        "" => "overview",
        "/jobs/{id:guid}" => "job",
        _ => pattern.TrimStart('/'),
    };

    /// <returns>Null when the thing in the address does not exist.</returns>
    public abstract Task<PageContent?> ShowAsync(PageRequest request, CancellationToken cancellationToken);
}

/// <summary>Who asks for which page.</summary>
internal sealed record PageRequest(HttpContext Http, StaffSession Staff, AdminSettings Policy)
{
    /// <summary>Buttons are shown only to those who may use them right now. The server decides again when one is used.</summary>
    public bool CanChange(string action) => Staff is { Role: StaffRole.Admin, IsConfirmed: true } && Policy.IsEnabled(action);

    /// <summary>The same for the changes that are possible while Dataverse is away, see <see cref="StaffAction.IsStop"/>.</summary>
    public bool CanStop(string action) => Staff.Role is StaffRole.Admin && Policy.IsEnabled(action);

    /// <summary>PostgreSQL takes no U+0000, also not in a filter. What replaces it matches nothing.</summary>
    public string? Query(string name) => Http.Request.Query[name].ToString().Replace('\0', '\uFFFD').Trim() is { Length: > 0 } value ? value : null;

    public Guid? RouteId(string name) => Guid.TryParse(Http.Request.RouteValues[name] as string, out var id) ? id : null;
}
