using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Portaqor.Calls;
using Portaqor.Configuration;
using Portaqor.Scry;
using Portaqor.Vestige;

namespace Portaqor.Admin;

/// <summary>
/// Sign-in of staff with OpenID Connect: authorization code with PKCE, nonce and state. It uses ASP.NET Core's handler without registering it as a
/// scheme of the application. The only scheme would become the default one of the host, and its middleware would run before every call of a page.
/// </summary>
internal sealed partial class StaffSignIn(
    IOptionsMonitor<OpenIdConnectOptions> options, StaffRoles roles, StaffSessions sessions, StaffAudit audit, StaffView view, IRedactor redactor, SiteRegistry sites, PortaqorSettings policy, ILogger<StaffSignIn> logger)
{
    /// <summary>Name of the options.</summary>
    public const string Scheme = "Portaqor.Staff";

    /// <summary>Registered with the identity provider as redirect address.</summary>
    public const string CallbackPath = "/admin/signin-oidc";

    private const string ChooseAccount = "choose_account";

    /// <summary>Sends the browser to the identity provider.</summary>
    public async Task BeginAsync(HttpContext http)
    {
        var properties = new AuthenticationProperties { RedirectUri = ReturnPath(http.Request.Query["return"]) };
        if (http.Request.Query.ContainsKey("another")) properties.SetParameter(ChooseAccount, true);
        await (await HandlerAsync(http)).ChallengeAsync(properties);
    }

    /// <summary>The browser comes back.</summary>
    public async Task CompleteAsync(HttpContext http)
    {
        if (!await (await HandlerAsync(http)).HandleRequestAsync()) await view.WriteAsync(http, StaffMessages.SignInFailed(null));
    }

    /// <summary>
    /// A path of this page and nothing else. The part before the query must be what the browser will ask for: without an escape, which a browser
    /// or a proxy can read as a dot or a slash, and unchanged when its dot segments are resolved.
    /// </summary>
    internal static string ReturnPath(string? path)
    {
        if (path is null || path.Contains("//", StringComparison.Ordinal) || path.Contains('\\') || !path.All(c => c is > ' ' and <= '~')) return "/admin";
        var end = path.AsSpan().IndexOfAny('?', '#');
        var address = end < 0 ? path : path[..end];
        return (address == "/admin" || address.StartsWith("/admin/", StringComparison.Ordinal)) && !address.Contains('%')
            && new Uri(AnyOrigin, address).AbsolutePath == address
                ? path : "/admin";
    }

    /// <summary>Only to resolve a path.</summary>
    private static readonly Uri AnyOrigin = new("https://staff.invalid");

    /// <summary>Where a person without a session goes. The host of the request is not used, because the cookie belongs to the configured one.</summary>
    public static Uri Address(AdminSettings settings, HttpRequest request) =>
        new(settings.PublicUrl, QueryHelpers.AddQueryString("/admin/sign-in", "return", request.GetEncodedPathAndQuery()));

    public static void Configure(OpenIdConnectOptions options, PortaqorSettings settings, IHostEnvironment host, TimeProvider time)
    {
        var admin = settings.Admin!;
        options.TimeProvider = time;
        options.Authority = admin.Authority.AbsoluteUri.TrimEnd('/');
        options.RequireHttpsMetadata = admin.Authority.Scheme == Uri.UriSchemeHttps;
        options.ClientId = admin.ClientId;
        options.CallbackPath = CallbackPath;
        options.ResponseType = OpenIdConnectResponseType.Code;
        // The answer comes with GET. A form from another site would need cookies that every other site can make the browser send.
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.UsePkce = true;
        options.Scope.Clear();
        foreach (var scope in admin.Scopes) options.Scope.Add(scope);
        options.MapInboundClaims = false;
        options.SaveTokens = false;
        options.DisableTelemetry = true;
        options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
        options.NonceCookie.SameSite = SameSiteMode.Lax;
        options.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;
        options.BackchannelTimeout = TimeSpan.FromSeconds(15);
        options.BackchannelHttpHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        options.Events = new OpenIdConnectEvents
        {
            OnRedirectToIdentityProvider = context =>
            {
                context.ProtocolMessage.RedirectUri = new Uri(admin.PublicUrl, CallbackPath).AbsoluteUri;
                if (context.Properties.GetParameter<bool?>(ChooseAccount) is true) context.ProtocolMessage.Prompt = "select_account";
                return Task.CompletedTask;
            },
            // Read at every sign-in, so a replaced secret or certificate works without a restart.
            OnAuthorizationCodeReceived = async context =>
            {
                var request = context.TokenEndpointRequest!;
                if (admin.Certificate is null)
                {
                    request.ClientSecret = admin.ClientSecret.Value;
                }
                else
                {
                    var provider = await context.Options.ConfigurationManager!.GetConfigurationAsync(context.HttpContext.RequestAborted);
                    using var certificate = StaffCertificate.Load(admin.Certificate, host);
                    if (certificate.NotAfter.ToUniversalTime() <= time.GetUtcNow().UtcDateTime)
                    {
                        // The provider would refuse it with an answer that says less.
                        context.Fail($"{admin.Certificate.Path} ended on {certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}.");
                        return;
                    }

                    request.ClientAssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
                    request.ClientAssertion = StaffCertificate.Sign(certificate, admin.ClientId, provider.TokenEndpoint, time.GetUtcNow());
                }
            },
            OnTokenValidated = context =>
            {
                if (IdOf(context.Principal!, "tid") != Guid.Parse(admin.TenantId)) context.Fail("The ID token belongs to another tenant.");
                else if (IdOf(context.Principal!, "oid") is null) context.Fail("The ID token has no object ID.");
                return Task.CompletedTask;
            },
            OnTicketReceived = context => context.HttpContext.RequestServices.GetRequiredService<StaffSignIn>().FinishAsync(context),
            OnRemoteFailure = context => context.HttpContext.RequestServices.GetRequiredService<StaffSignIn>().FailAsync(context),
        };
    }

    private async Task<OpenIdConnectHandler> HandlerAsync(HttpContext http)
    {
        // Its own log would show state and nonce at the lowest level. What went wrong is logged in FailAsync.
        var handler = new OpenIdConnectHandler(options, NullLoggerFactory.Instance, HtmlEncoder.Default, UrlEncoder.Default);
        await handler.InitializeAsync(new AuthenticationScheme(Scheme, null, typeof(OpenIdConnectHandler)), http);
        return handler;
    }

    /// <summary>The identity is proven. Dataverse decides whether this person may come in.</summary>
    private async Task FinishAsync(TicketReceivedContext context)
    {
        var http = context.HttpContext;
        context.HandleResponse();
        var objectId = IdOf(context.Principal!, "oid")!.Value;
        try
        {
            if (await roles.FindAsync(objectId, http.RequestAborted) is not { } role)
            {
                var refused = $"staff:{objectId:D}";
                LogNoRole(logger, objectId, sites.Primary.Name, refused);
                await audit.AddAsync(StaffAudit.SignIn, objectId, null, AuditOutcome.Denied, ["No enabled Dataverse user with one of the two roles."], http.RequestAborted);
                await view.WriteAsync(http, StaffMessages.NoRole);
                return;
            }

            // First, so that nobody works in a session that the audit does not know.
            await audit.AddAsync(StaffAudit.SignIn, objectId, role, AuditOutcome.Succeeded, [], http.RequestAborted);
            await sessions.BeginAsync(http, objectId, NameOf(context.Principal!), role, http.RequestAborted);
            var originator = $"staff:{objectId:D}";
            LogSignedIn(logger, objectId, role, sites.Primary.Name, originator);
            http.Response.Redirect(ReturnPath(context.ReturnUri));
        }
        catch (PortaqorException exception) when (exception.Code is ErrorCode.Unavailable)
        {
            await view.WriteAsync(http, StaffMessages.SignInUnavailable);
        }
    }

    private Task FailAsync(RemoteFailureContext context)
    {
        context.HandleResponse();
        var reference = Reference.New();
        var reason = policy.Diagnostics.OmitReasons ? "-" : context.Failure is { } failure ? redactor.Describe(failure) : "No reason was given.";
        var network = RequestJournal.Network(context.HttpContext.Connection.RemoteIpAddress, policy.Diagnostics.OmitNetwork);
        LogFailed(logger, reference, reason, sites.Primary.Name, "staff:unknown", network);
        return view.WriteAsync(context.HttpContext, StaffMessages.SignInFailed(reference));
    }

    private static Guid? IdOf(ClaimsPrincipal principal, string claim) =>
        principal.FindAll(claim).ToList() is [var one] && Guid.TryParseExact(one.Value, "D", out var id) && id != Guid.Empty ? id : null;

    private static string NameOf(ClaimsPrincipal principal)
    {
        var name = string.Concat((principal.FindFirst("name")?.Value ?? "").EnumerateRunes().Where(letter => !Rune.IsControl(letter)).Take(100)).Trim();
        return name.Length == 0 ? "Staff" : name;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Staff member {ObjectId} signed in as {Role}. {Environment}/-, {Originator}.")]
    private static partial void LogSignedIn(ILogger logger, Guid objectId, StaffRole role, string environment, string originator);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Staff member {ObjectId} was refused: no enabled Dataverse user with one of the two roles. {Environment}/-, {Originator}.")]
    private static partial void LogNoRole(ILogger logger, Guid objectId, string environment, string originator);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A staff sign-in failed. Reference {Reference}, {Environment}/-, {Originator}, from {Network}: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reference, string reason, string environment, string originator, string? network);
}
