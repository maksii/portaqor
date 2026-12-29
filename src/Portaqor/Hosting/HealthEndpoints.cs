using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Portaqor.Hosting;

/// <summary>
/// Four addresses for the hosting platform. They show no addresses and no errors, because anybody may call them. The only names are those of
/// environments that wait for their startup check, as the settings call them, and only when there are several.
/// </summary>
internal static class HealthEndpoints
{
    private const string Checks = "checks";

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/health/live", (HttpContext http) => Answer(http, StatusCodes.Status200OK)).ExcludeFromDescription();
        endpoints.MapGet("/health/started", (HttpContext http, StartupService startup) =>
            Answer(http, startup.HasStarted ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable)).ExcludeFromDescription();
        endpoints.MapGet("/health/ready", (HttpContext http, StartupService startup) =>
            Answer(http, startup.TakesCalls ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable)).ExcludeFromDescription();
        endpoints.MapGet("/health/dependencies", async (HttpContext http, DependencyStates states, StartupState startup, StartupService service, PortaqorModel model) =>
        {
            var works = await states.AskAsync();
            http.Response.Headers.CacheControl = "no-store";
            var waiting = Waiting(startup, model.Sites.Environments.Count).ToList();
            var entries = works.Select(state => (state.Key, Text: state.Value ? "available" : "unavailable")).Concat(waiting.Select(key => (Key: key, Text: "waiting")));
            // Checks that are open during a start are no outage, and nobody should be woken up for them.
            var isWell = works.Values.All(state => state) && (waiting.Count == 0 || !service.IsLate);
            return Results.Json(
                new SortedDictionary<string, string>(entries.ToDictionary(state => state.Key, state => state.Text), StringComparer.Ordinal),
                statusCode: isWell ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        }).ExcludeFromDescription();
    }

    /// <summary>
    /// The startup checks that calls still wait for. A dependency can answer while they are open, and then every call is refused although everything
    /// looks available.
    /// </summary>
    private static IEnumerable<string> Waiting(StartupState startup, int environments) =>
        startup.Unchecked is not { } open ? [Checks] : environments == 1 ? open.Select(_ => Checks) : open.Select(environment => $"{Checks}.{environment.Name}");

    private static IResult Answer(HttpContext http, int status)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.StatusCode(status);
    }
}
