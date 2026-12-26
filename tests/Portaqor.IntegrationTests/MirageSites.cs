using System.Net.Http.Headers;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests;

/// <summary>
/// Portals of the sample environment for the product in place of the fakes, with their signing keys and the identities of the two applications. Sites and
/// environments have the names that the sample gives them, such as <c>partners</c> and <c>main</c>.
/// </summary>
public sealed class MirageSites(MirageEnvironment mirage, params string[] portals)
{
    public MirageEnvironment Mirage => mirage;

    /// <param name="folder">Where <see cref="WriteKeysAsync"/> puts the public keys.</param>
    public Dictionary<string, string?> Settings(string folder)
    {
        var settings = new Dictionary<string, string?>();
        foreach (var name in portals)
        {
            var (environment, organization) = mirage.Organizations.Single(entry => entry.Value.Portals.ContainsKey(name));
            var (portal, path) = (organization.Portals[name], $"Portaqor:Sites:{name}");
            settings[$"Portaqor:Environments:{environment}:Url"] = organization.Dataverse.GetLeftPart(UriPartial.Authority);
            settings[$"Portaqor:Environments:{environment}:Primary"] = mirage.Organizations[environment].Portals.ContainsKey(portals[0]) ? "true" : "false";
            settings[$"{path}:Environment"] = environment;
            settings[$"{path}:WebsiteId"] = portal.WebsiteId.ToString("D");
            settings[$"{path}:PermissionModel"] = portal.EnhancedAuthorization ? "Enhanced" : "Standard";
            settings[$"{path}:Issuer"] = portal.Issuer;
            settings[$"{path}:Origin"] = portal.Origin.GetLeftPart(UriPartial.Authority);
            settings[$"{path}:ClientId"] = portal.ClientId;
            settings[$"{path}:PublicKeys:0"] = Path.Combine(folder, $"{name}.pem");
        }

        return settings;
    }

    public async Task WriteKeysAsync(string folder)
    {
        foreach (var name in portals) await File.WriteAllTextAsync(Path.Combine(folder, $"{name}.pem"), await mirage.PublicKeyAsync(name), TestContext.Current.CancellationToken);
    }

    public async Task<DataverseToken> TokenAsync(DataverseTokenRequest request, CancellationToken cancellationToken) => new(
        await mirage.ApplicationTokenAsync(request.Purpose is DataversePurpose.Pages ? "pages" : "jobs", request.Environment, cancellationToken), DateTimeOffset.UtcNow.AddMinutes(30));

    /// <summary>A client as a page of the portal has it, with a token that the portal gave. Without a contact it sends none.</summary>
    public Task<HttpClient> ClientAsync(Product product, string? contact, string portal) => ClientAsync(product.Url, contact, portal);

    /// <summary>The same for a host at another address, such as a process of its own.</summary>
    public async Task<HttpClient> ClientAsync(Uri address, string? contact, string portal)
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = address };
        client.DefaultRequestHeaders.Add("Origin", mirage.Portal(portal).Origin.GetLeftPart(UriPartial.Authority));
        client.DefaultRequestHeaders.Add("Portaqor-Client", "1.0.0");
        if (contact is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await mirage.TokenAsync(contact, portal));
        return client;
    }
}
