namespace Portaqor.Tests.Guides;

/// <summary>What a reader adds to the examples and the documents leave to the environment: identities, connection strings and secrets, all invented.</summary>
internal static class DocExampleSettings
{
    /// <summary>Every document needs these.</summary>
    public static Dictionary<string, string?> Basics() => new()
    {
        ["Identities:Pages"] = "11111111-1111-1111-1111-111111111111",
        ["Identities:Jobs"] = "22222222-2222-2222-2222-222222222222",
        ["ConnectionStrings:Portaqor"] = "Host=localhost",
    };

    /// <summary>The whole settings of the reference name services, callers and receivers, which need secrets.</summary>
    public static Dictionary<string, string?> WithSecrets() => new(Basics())
    {
        ["Portaqor:Proxy:None"] = "true",
        ["Portaqor:Services:erp:ClientSecret"] = "invented-secret",
        ["Portaqor:Services:contracts:Key"] = "invented-key",
        ["Portaqor:Callers:shop:Secrets"] = "a secret of the shop, long enough",
        ["Portaqor:WebhookEndpoints:warehouse:Secrets"] = "whsec_" + Convert.ToBase64String(new byte[32]),
    };
}
