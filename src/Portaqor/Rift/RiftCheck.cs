using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Hosting;

namespace Portaqor.Rift;

/// <summary>Looks at the files and settings of integrations before the first call needs them. It contacts nobody.</summary>
internal sealed class RiftCheck(Registrations registrations, CallerTokens tokens, ClientCertificates certificates) : IStartupCheck
{
    public int Order => 60;

    public async Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        await tokens.LoadAsync(report, cancellationToken);
        foreach (var (service, certificate) in ServiceCertificates(registrations)) Check(service, certificate, report);

        foreach (var caller in registrations.Callers.Values.Where(caller => caller.SignIn.Kind is CallerSignInKind.HmacSha256))
        {
            foreach (var definition in caller.Events.Values.Where(definition => definition.IdHeader is not null))
            {
                report.Warning(
                    $"caller {caller.Name}, event {definition.Name}: the header '{definition.IdHeader}' counts as event ID only when the provider signs it too, in SignedPrefix. "
                    + "Otherwise the content is the ID, and two events with the same content count as one. Use EventId when the body has the ID.");
            }
        }
    }

    /// <summary>The services that sign in with a certificate.</summary>
    internal static IEnumerable<(string Service, CertificateSettings Certificate)> ServiceCertificates(Registrations registrations) =>
        from service in registrations.Services.Values
        where service.SignIn.Kind is ServiceSignInKind.ClientCredentials && service.Settings.Certificate is not null
        select (service.Name, service.Settings.Certificate!);

    private void Check(string service, CertificateSettings settings, StartupReport report)
    {
        try
        {
            certificates.Load(service, settings).Dispose();
        }
        catch (PortaqorException exception)
        {
            report.Error(exception.Message);
        }
    }
}

/// <summary>
/// Warns about keys of callers and certificates of services that end, also in a service that runs for months without a call of them.
/// </summary>
internal sealed class RiftExpiryWatch(Registrations registrations, CallerTokens tokens, ClientCertificates certificates, Notices notices) : IExpiryWatch
{
    public void Look()
    {
        foreach (var caller in registrations.Callers.Values) notices.Set($"callers/{caller.Name}", tokens.Endings(caller.Name), caller.Sites[0].Environment, caller.Sites is [var only] ? only : null);
        foreach (var (service, certificate) in RiftCheck.ServiceCertificates(registrations))
        {
            try
            {
                // Reading it tells staff when it ends.
                certificates.Load(service, certificate).Dispose();
            }
            catch (PortaqorException exception)
            {
                notices.Set($"services/{service}", [exception.Message], null);
            }
        }
    }
}
