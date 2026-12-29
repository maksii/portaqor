#nullable enable
using System;
using Azure.Core;

namespace Portaqor;

/// <summary>Optional adapters for a host that references Azure.Core, for example through Azure.Identity.</summary>
internal static class AzureCredentials
{
    /// <summary>Use one credential for every request, or separate credentials for page requests and jobs.</summary>
    public static PortaqorBuilder DataverseToken(this PortaqorBuilder builder, TokenCredential pages, TokenCredential? jobs = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        return builder.DataverseToken(purpose => purpose == DataversePurpose.Jobs ? jobs ?? pages : pages);
    }

    /// <summary>Choose a credential on demand, for example to load certificates only when the host needs them.</summary>
    public static PortaqorBuilder DataverseToken(this PortaqorBuilder builder, Func<DataversePurpose, TokenCredential> credential)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(credential);
        return builder.DataverseToken(async (request, cancel) =>
        {
            var token = await credential(request.Purpose).GetTokenAsync(new TokenRequestContext([request.Scope]), cancel);
            return new DataverseToken(token.Token, token.ExpiresOn);
        });
    }
}
