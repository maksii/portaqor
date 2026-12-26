using Microsoft.AspNetCore.Http;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Sigil;

namespace Portaqor.Pipeline;

/// <summary>The authentication part of a page call, without creating a call or granting access to any operation.</summary>
internal sealed class PortalIdentityVerifier(SiteRegistry sites, Registrations registrations, IPortalTokenVerifier tokens) : IPortalIdentityVerifier
{
    public async ValueTask<PortalIdentity?> VerifyAsync(string site, HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(site) || sites.Find(site) is not { } selected
            || request.QueryString.HasValue || HttpMethods.IsOptions(request.Method)
            || !PageHeaders.AllowsOrigin(request, selected, out _)
            || !PageHeaders.HasSupportedClient(request) || !PageHeaders.HasKnownType(request)
            || !PageHeaders.TryReadInformation(request, registrations, out _)
            || request.Headers[PageHeaders.JobKey].Count > 0 || PageHeaders.ReadBearer(request.Headers.Authorization) is not { } token)
            return null;

        return await tokens.VerifyAsync(selected, token, request.HttpContext.RequestAborted) is TokenResult.Accepted accepted
            ? new PortalIdentity(selected.Info, accepted.ContactId, accepted.ExpiresAt)
            : null;
    }
}
