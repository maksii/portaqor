// A small application for the tests of "dotnet portaqor dev". It knows its site, but neither an address nor a key nor a database.
using System.Text.Json;
using Npgsql;
using Portaqor;

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration;
if (args.Length == 0 && settings["Dev:Start"] == "exit") return 7;
var http = new HttpClient();
builder.AddPortaqor(p =>
{
    p.DataverseToken(async (request, cancellationToken) =>
    {
        // As the identity library of Azure asks for the token of a managed identity.
        using var ask = new HttpRequestMessage(
            HttpMethod.Get, $"{settings["AZURE_POD_IDENTITY_AUTHORITY_HOST"]}/metadata/identity/oauth2/token?api-version=2018-02-01&resource={request.Url}&client_id={settings[$"Dev:{request.Purpose}"]}");
        ask.Headers.Add("Metadata", "true");
        using var answer = await http.SendAsync(ask, cancellationToken);
        answer.EnsureSuccessStatusCode();
        using var token = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancellationToken));
        return new DataverseToken(token.RootElement.GetProperty("access_token").GetString()!, DateTimeOffset.UtcNow.AddHours(1));
    });
    p.Operation<None, Greeting>("greet").WithoutRecord("It only greets.").Allow(Rule.SignedIn()).ReadOnly().Handle((_, _, _) => Task.FromResult(new Greeting("Hello")));
});
var app = builder.Build();
app.MapPortaqor();
// For the test that looks whether the database has ended.
app.MapGet("/database", () => new NpgsqlConnectionStringBuilder(settings.GetConnectionString("Portaqor")).Port);
return await app.RunPortaqorAsync(args);

internal sealed record Greeting(string Text);
