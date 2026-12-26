using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Sample.Integration;

/// <summary>
/// Stands in for the ERP system of the company, so that the sample works without one. It is part of the sample host only so that nothing else has to
/// be started; it is switched on by <c>Sample:FakeErp:Enabled</c>. It checks the key and the signature as the real one would, and keeps in memory
/// the last calls that it received.
/// </summary>
public static class FakeErp
{
    public static void MapFakeErp(this IEndpointRouteBuilder app, IConfiguration settings)
    {
        var key = Encoding.UTF8.GetBytes(settings["Portaqor:Services:erp:Key"] ?? "");
        var secrets = settings.GetSection("Portaqor:WebhookEndpoints:erp:Secrets");
        var secret = secrets.Value ?? secrets.GetChildren().FirstOrDefault()?.Value;
        var noPricesFor = settings.GetSection("Sample:FakeErp:NoPricesFor").Get<Guid[]>() ?? [];
        var received = new ReceivedCalls();

        // What Portaqor calls, with the API key of the service.
        var api = app.MapGroup("/fake-erp").AddEndpointFilter(async (context, next) =>
            key.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(context.HttpContext.Request.Headers["x-api-key"].ToString()), key)
                ? await next(context)
                : Results.Unauthorized());
        api.MapGet("prices/{number}", (string number) => new Price(100 + number.Sum(letter => letter) % 900));
        api.MapGet("price-access/{account:guid}", (Guid account) => new PriceAccess(!noPricesFor.Contains(account)));
        api.MapPost("imports", async (HttpRequest request) =>
        {
            received.Add($"import {request.Headers["Idempotency-Key"]} {await ReadAsync(request)}");
            return Results.Ok();
        });
        api.MapGet("received", () => received.All);

        // The outgoing webhooks of Portaqor, which are signed by the rules of Standard Webhooks.
        app.MapPost("/fake-erp/webhooks", async (HttpRequest request) =>
        {
            var body = await ReadAsync(request);
            if (!IsSigned(request, body, secret)) return Results.Unauthorized();
            received.Add($"webhook {request.Headers["webhook-id"]} {body}");
            return Results.Ok();
        });
    }

    private static bool IsSigned(HttpRequest request, string body, string? secret)
    {
        var timestamp = request.Headers["webhook-timestamp"].ToString();
        if (secret is null || !long.TryParse(timestamp, out var sent) || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - sent) > 300) return false;

        var signed = Encoding.UTF8.GetBytes($"{request.Headers["webhook-id"]}.{timestamp}.{body}");
        var expected = Encoding.UTF8.GetBytes($"v1,{Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret["whsec_".Length..]), signed))}");
        // Several signatures while a secret is replaced.
        return request.Headers["webhook-signature"].ToString().Split(' ')
            .Any(signature => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(signature), expected));
    }

    private static async Task<string> ReadAsync(HttpRequest request)
    {
        using var reader = new StreamReader(request.Body);
        return await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
    }

    private sealed class ReceivedCalls
    {
        private readonly ConcurrentQueue<string> _calls = new();

        public string[] All => [.. _calls];

        public void Add(string call)
        {
            _calls.Enqueue(call);
            while (_calls.Count > 100) _calls.TryDequeue(out _);
        }
    }
}
