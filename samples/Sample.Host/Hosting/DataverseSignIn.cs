using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Portaqor;

namespace Sample.Hosting;

/// <summary>
/// Signs the application in to Dataverse, as the settings under <c>Sample:SignIn</c> say. There is one credential for each environment and purpose, so
/// that each organization and each of the two application users has its own. A setting under <c>Environments:{name}</c> replaces the common one for that
/// environment only.
/// </summary>
/// <remarks>
/// <c>Method</c> is <c>ManagedIdentity</c> (on Azure), <c>Certificate</c> (from a mounted file, for any host) or <c>FederatedIdentity</c> (a token file
/// that another identity provider writes, <c>TokenFile</c>, or one for each purpose). Each purpose has <c>Pages:ClientId</c> and <c>Jobs:ClientId</c>.
/// No secret is read.
/// </remarks>
public sealed class DataverseSignIn(IConfiguration settings)
{
    private readonly ConcurrentDictionary<(string Environment, DataversePurpose Purpose), TokenCredential> _credentials = new();

    public async Task<DataverseToken> TokenAsync(DataverseTokenRequest request, CancellationToken cancellationToken)
    {
        var credential = _credentials.GetOrAdd((request.Environment, request.Purpose), key => Create(key.Environment, key.Purpose));
        var scope = new Uri(request.Url, ".default").AbsoluteUri;
        var token = await credential.GetTokenAsync(new TokenRequestContext([scope]), cancellationToken);
        return new DataverseToken(token.Token, token.ExpiresOn);
    }

    private TokenCredential Create(string environment, DataversePurpose purpose)
    {
        string? Find(string key) => settings[$"Environments:{environment}:{key}"] ?? settings[key];
        string Require(string key) => Find(key) ?? throw new InvalidOperationException($"Sample:SignIn:{key} is required (environment '{environment}').");

        switch (Require("Method"))
        {
            case "ManagedIdentity":
                var id = Find($"{purpose}:ClientId") is { } userAssigned ? ManagedIdentityId.FromUserAssignedClientId(userAssigned) : ManagedIdentityId.SystemAssigned;
                var managed = new ManagedIdentityCredentialOptions(id);
                // For a simulator, or for a host that answers elsewhere than the metadata address of Azure. Each organization can have its own.
                if (Find("IdentityEndpoint") is { } endpoint) managed.Transport = new HttpClientTransport(new Redirect(new Uri(endpoint)));
                return new ManagedIdentityCredential(managed);

            case "Certificate":
                var certificate = X509Certificate2.CreateFromPemFile(Require($"{purpose}:CertificateFile"), Find($"{purpose}:KeyFile"));
                var options = new ClientCertificateCredentialOptions();
                Point(options, Find, custom => options.DisableInstanceDiscovery = custom);
                return new ClientCertificateCredential(Require("TenantId"), Require($"{purpose}:ClientId"), certificate, options);

            case "FederatedIdentity":
                var federated = new WorkloadIdentityCredentialOptions
                {
                    TenantId = Require("TenantId"),
                    ClientId = Require($"{purpose}:ClientId"),
                    TokenFilePath = Find($"{purpose}:TokenFile") ?? Require("TokenFile"),
                };
                Point(federated, Find, custom => federated.DisableInstanceDiscovery = custom);
                return new WorkloadIdentityCredential(federated);

            case var other:
                throw new InvalidOperationException($"Sample:SignIn:Method is '{other}'. Use ManagedIdentity, Certificate or FederatedIdentity.");
        }
    }

    /// <summary>Another authority than Microsoft's own, such as that of a simulator or a private cloud.</summary>
    private static void Point(TokenCredentialOptions options, Func<string, string?> find, Action<bool> withoutDiscovery)
    {
        if (find("AuthorityHost") is not { } authority) return;
        options.AuthorityHost = new Uri(authority);
        // Microsoft's list of known authorities does not have it.
        withoutDiscovery(true);
        if (find("AuthorityCertificate") is { } file) options.Transport = Trusting(file);
    }

    /// <summary>Trusts one certificate authority for this sign-in, and nothing else in the process. The name of the server is still checked.</summary>
    private static HttpClientTransport Trusting(string file)
    {
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificateFromFile(file));
        return new HttpClientTransport(new SocketsHttpHandler { SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy } });
    }

    /// <summary>Sends each request to the same path of another host. The SDK knows only the fixed addresses of Azure.</summary>
    private sealed class Redirect(Uri endpoint) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Scheme = endpoint.Scheme, Host = endpoint.Host, Port = endpoint.Port }.Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }
}
