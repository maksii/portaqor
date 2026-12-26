using Portaqor;
using Portaqor.Admin;
using Sample.Cases;
using Sample.Desk;
using Sample.Hosting;
using Sample.Integration;
using Sample.Orders;

// The sample consumer: the service desk of an invented company. It registers what its portal pages may do, and nothing else exists.
// samples/environment has the portals and Dataverse that it runs against. Commands, such as "upgrade" and "check", are those of Portaqor.
var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration;
var signIn = new DataverseSignIn(settings.GetSection("Sample:SignIn"));
var environments = SampleSites.Read(settings);
var erp = Has("Portaqor:Services:erp");

builder.AddSampleTelemetry();
builder.Services.ProtectKeys(settings.GetSection("Sample:DataProtection"));
if (settings["Sample:Files:Folder"] is { Length: > 0 } folder) builder.Services.AddSingleton<ITemporaryFileStore>(new LocalDiskFileStore(folder));
builder.Services.AddSingleton(new ErpLink(erp));

builder.AddPortaqor(p =>
{
    p.DataverseToken(signIn.TokenAsync);
    // Where a call came from. The pages send it, the log keeps it, and no rule uses it.
    p.AdditionalInformation("page", maxLength: 200, pattern: "/[a-z0-9/-]*");
    p.Add<CaseModule>().Add<ConversationModule>().Add<PublicStatusModule>().Add<OrderModule>();

    var primary = environments.FirstOrDefault(environment => environment.Primary)?.Sites ?? [];
    if (erp) Erp.Register(p, new SampleTargets(Has("Portaqor:Callers:erp"), primary));
    Background.Register(p, environments, caller => Has($"Portaqor:Callers:{caller}"));

    if (Has($"Portaqor:Sites:{DeskModule.Site}") && Has($"Portaqor:AccessPaths:{DeskModule.ReadPath}")) DeskModule.Register(p);
    // The staff page, with the security roles of Portaqor:Admin:AdminRoleId and ViewerRoleId.
    if (Has("Portaqor:Admin")) p.AddAdmin();
});

var app = builder.Build();
app.MapPortaqor();
if (settings.GetValue<bool>("Sample:FakeErp:Enabled")) app.MapFakeErp(settings);
return await app.RunPortaqorAsync(args);

bool Has(string section) => settings.GetSection(section).Exists();
