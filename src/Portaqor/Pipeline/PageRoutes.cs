using System.Collections.Frozen;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;

namespace Portaqor.Pipeline;

/// <summary>The routes for operations and for starting jobs, and the answer for every other address under <c>/v1</c>.</summary>
internal sealed class PageRoutes(IPageEdge edge, PageServices services, Registrations registrations, UnknownNames unknown) : IEndpointModule
{
    /// <summary>Answers like a registration that does not exist: 401 without a token and 403 with one.</summary>
    private static readonly PageRoute Unknown = new(CallKind.Operation, "unknown", static _ => null);

    // One name for all addresses without a registration. The name goes into metrics, stored rows and the key that bounds them, so it
    // must not be text of the caller. The address itself is in the request scope of the host's logs.
    private static readonly PageRoute UnknownJob = Unknown with { Kind = CallKind.JobRequest };

    // Made once. A call only looks its name up.
    private readonly FrozenDictionary<string, PageRoute> _operations = registrations.Operations.ToFrozenDictionary(
        pair => pair.Key,
        pair => new PageRoute(CallKind.Operation, pair.Value.Label, site => pair.Value.Sites.Contains(site) ? pair.Value : null),
        StringComparer.Ordinal);

    private readonly FrozenDictionary<string, PageRoute> _jobs = registrations.Jobs.Where(pair => pair.Value.StartableByPages).ToFrozenDictionary(
        pair => pair.Key,
        pair => new PageRoute(CallKind.JobRequest, pair.Value.Label, site => pair.Value.Sites.Contains(site) ? pair.Value : null),
        StringComparer.Ordinal);

    public void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/{site}/operations/{name}", RunOperation).ExcludeFromDescription();
        endpoints.MapPost("/v1/{site}/jobs/{name}", StartJob).ExcludeFromDescription();
        // Less exact than every other route, so these get only what no module takes. That includes every preflight.
        endpoints.Map("/v1/{site?}", Refuse).ExcludeFromDescription();
        endpoints.Map("/v1/{site}/{**rest}", Refuse).ExcludeFromDescription();
    }

    private Task RunOperation(HttpContext http) => edge.RunAsync(
        http, Find(_operations, http, Unknown, unknown.OfOperation), (caller, aborted) => new OperationRun(services, caller, (OperationDefinition)caller.Call.Definition!).RunAsync(aborted));

    private Task StartJob(HttpContext http) => edge.RunAsync(
        http, Find(_jobs, http, UnknownJob, unknown.OfJob), (caller, aborted) => new JobStartRun(services, caller, (JobDefinition)caller.Call.Definition!).RunAsync(aborted));

    private Task Refuse(HttpContext http) => edge.RunAsync(http, Unknown, static (_, _) => Task.CompletedTask);

    /// <summary>For an unknown name a route that finds nothing.</summary>
    private static PageRoute Find(FrozenDictionary<string, PageRoute> routes, HttpContext http, PageRoute unknown, Func<string?, Func<SiteRuntime, string>?> hint)
    {
        var name = http.Request.RouteValues["name"] as string;
        var route = name is not null && routes.TryGetValue(name, out var known) ? known : unknown;
        return hint(name) is { } text ? route with { Hint = text } : route;
    }
}
