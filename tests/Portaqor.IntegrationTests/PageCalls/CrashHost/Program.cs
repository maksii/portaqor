using Portaqor;

// The product as a program of its own, for a test that kills it in the middle of a call. It has the settings of the test and signs in to its fake Dataverse.
var builder = WebApplication.CreateBuilder(args);
builder.AddPortaqor(p =>
{
    p.DataverseToken((request, _) => Task.FromResult(new DataverseToken(builder.Configuration[$"CrashHost:{request.Purpose}"]!, DateTimeOffset.UtcNow.AddHours(1))));
    CrashHost.Registrations.Add(p);
    if (builder.Configuration["CrashHost:Limits"] is not null) CrashHost.Limits.Add(p);
});
var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);
