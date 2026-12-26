using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Portaqor.Hosting;

/// <summary>Three addresses for the hosting platform. They show no names, addresses or errors, because anybody may call them.</summary>
internal static class HealthEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/health/live", (HttpContext http) => Answer(http, StatusCodes.Status200OK)).ExcludeFromDescription();
        endpoints.MapGet("/health/ready", (HttpContext http, StartupService startup) =>
            Answer(http, startup.TakesCalls ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable)).ExcludeFromDescription();
        endpoints.MapGet("/health/dependencies", async (HttpContext http, DependencyStates states) =>
        {
            var works = await states.AskAsync();
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                works.ToDictionary(state => state.Key, state => state.Value ? "available" : "unavailable"),
                statusCode: works.Values.All(state => state) ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        }).ExcludeFromDescription();
    }

    private static IResult Answer(HttpContext http, int status)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.StatusCode(status);
    }
}
