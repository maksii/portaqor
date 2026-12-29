using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Portaqor.Admin.Pages;
using Portaqor.Configuration;
using Portaqor.Hosting;
using Portaqor.Scry;

namespace Portaqor.Admin;

/// <summary>Registers the module Admin.</summary>
internal static class AdminSetup
{
    public static void Add(IServiceCollection services)
    {
        RedactedLogger.Register(services, typeof(AdminSetup).Assembly);
        services.AddSingleton<AdminQueries>();
        services.AddSingleton<DashboardData>();
        services.AddSingleton<DashboardActivity>();
        services.AddSingleton<IRequestActivity>(provider => provider.GetRequiredService<DashboardActivity>());
        services.AddSingleton<IInstanceActivity>(provider => provider.GetRequiredService<DashboardActivity>());
        services.AddSingleton<StaffData>();
        services.AddSingleton<DataEndpoints>();
        services.AddSingleton<StaffRoles>();
        services.AddSingleton<StaffSessions>();
        services.AddSingleton<StaffAudit>();
        services.AddSingleton<StaffSignIn>();
        services.AddSingleton<StaffView>();
        services.AddSingleton<StaffActions>();
        services.AddSingleton<IEndpointModule, AdminEndpoints>();
        services.AddSingleton<IStartupCheck, StaffCertificateCheck>();
        services.AddSingleton<IExpiryWatch, StaffCertificateWatch>();
        services.AddSingleton<IDependencyHealth, StaffCertificateWatch>();

        services.AddSingleton<StaffPage, OverviewPage>();
        services.AddSingleton<StaffPage, JobsPage>();
        services.AddSingleton<StaffPage, JobPage>();
        services.AddSingleton<StaffPage, SchedulesPage>();
        services.AddSingleton<StaffPage, IncomingPage>();
        services.AddSingleton<StaffPage, WebhooksPage>();
        services.AddSingleton<StaffPage, ProblemsPage>();
        services.AddSingleton<StaffPage, ReferencePage>();
        services.AddSingleton<StaffPage, AuditPage>();
        services.AddSingleton<StaffPage, LoggingPage>();
        services.AddSingleton<StaffPage, TemporaryPage>();
        services.AddSingleton<StaffPage, SessionsPage>();

        services.AddOptions<OpenIdConnectOptions>(StaffSignIn.Scheme).Configure<PortaqorSettings, IHostEnvironment, TimeProvider>(StaffSignIn.Configure);
        // What AddOpenIdConnect would add as well, without the scheme.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<OpenIdConnectOptions>, OpenIdConnectPostConfigureOptions>());
    }
}
