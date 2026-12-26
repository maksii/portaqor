using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Portaqor.Performance.Roles;

/// <summary>
/// The minimal loader of <c>bulk</c>: it updates the same rows as the bulk job with <c>UpdateMultiple</c>, 100 rows each, a given number at once, and does
/// nothing else. Arguments: url, rows or seconds, parallel, contacts, items, payload. Its last line of output is the result as JSON.
/// </summary>
internal static class LoaderRole
{
    private const int RowsOfMessage = 100;

    public static async Task<int> RunAsync(string[] args)
    {
        var options = args.Select(argument => argument.Split('=', 2)).ToDictionary(part => part[0], part => part[1], StringComparer.Ordinal);
        var url = new Uri(options["url"]);
        var parallel = int.Parse(options["parallel"], null);
        // Either a number of rows, or as many as fit into a time.
        var seconds = options.TryGetValue("seconds", out var text) ? int.Parse(text, null) : 0;
        var input = new BulkInput(seconds > 0 ? 0 : long.Parse(options["rows"], null), seconds, 0, int.Parse(options["contacts"], null),
            int.Parse(options["items"], null), int.Parse(options["payload"], null));

        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(2) };
        var token = await HostRole.TokenAsync(client, new DataverseTokenRequest("main", url, DataversePurpose.Jobs), CancellationToken.None);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        var address = new Uri(url, $"/api/data/v9.2/{World.Table}s/Microsoft.Dynamics.CRM.UpdateMultiple");
        var payload = new string('y', input.Payload);

        var clock = Stopwatch.StartNew();
        var messages = seconds > 0
            ? Enumerable.Range(0, int.MaxValue).TakeWhile(_ => clock.Elapsed.TotalSeconds < seconds)
            : Enumerable.Range(0, (int)((input.Rows + RowsOfMessage - 1) / RowsOfMessage));
        long sent = 0;
        await Parallel.ForEachAsync(messages, new ParallelOptions { MaxDegreeOfParallelism = parallel }, async (message, cancellationToken) =>
        {
            var targets = new JsonArray();
            for (var i = 0; i < RowsOfMessage; i++)
            {
                targets.Add(new JsonObject
                {
                    ["@odata.type"] = $"Microsoft.Dynamics.CRM.{World.Table}",
                    [$"{World.Table}id"] = input.Row((message * (long)RowsOfMessage) + i),
                    ["perf_payload"] = payload,
                });
            }

            var body = JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["Targets"] = targets });
            while (true)
            {
                using var content = new ByteArrayContent(body);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var response = await client.PostAsync(address, content, cancellationToken);
                // The loader runs at the limit of simultaneous requests and shares its application with the host, so it can be told to wait, as
                // every caller of Dataverse has to.
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1), cancellationToken);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                break;
            }

            Interlocked.Add(ref sent, RowsOfMessage);
        });

        Console.WriteLine(JsonSerializer.Serialize(new { rows = sent, seconds = clock.Elapsed.TotalSeconds }));
        return 0;
    }
}
