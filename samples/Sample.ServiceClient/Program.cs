// Microsoft's Dataverse SDK with early-bound classes in an operation of Portaqor.
//
// The SDK has the rights of the application user, so the operation names the record and its rule first. Calls through the SDK do not follow Portaqor's limits,
// retries, cancellation or logging; the log says only that the handler asked for this access, and why. For most work, context.Record(...) is the better way.
//
// The SDK drops the port of a plain HTTP address. That matters only against a simulator, see samples/environment.
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Query;
using Portaqor;
using Sample.Hosting;
using Sample.Sdk;

var builder = WebApplication.CreateBuilder(args);
var signIn = new DataverseSignIn(builder.Configuration.GetSection("Sample:SignIn"));
builder.AddPortaqor(p =>
{
    p.DataverseToken(signIn.TokenAsync);
    p.Operation<CaseComment, AddedComment>("case.comment")
        .OnRecord("smp_case", input => input.CaseId, Privilege.Read | Privilege.Write)
        .Allow(Rule.Baseline())
        .TimeLimit(TimeSpan.FromSeconds(20))
        .Handle(async (context, input, cancellationToken) =>
        {
            var dataverse = context.AsApplication("Comments with Microsoft's SDK, after the check on the case.");
            // It connects while it is constructed, with a few requests of its own, and by default waits and tries again by itself when Dataverse is busy.
            using var client = new ServiceClient(dataverse.Url, _ => dataverse.GetTokenAsync(cancellationToken), useUniqueInstance: true, context.Logger) { MaxRetryCount = 0 };
            if (!client.IsReady) throw new InvalidOperationException("The SDK could not connect to Dataverse.", client.LastException);

            var found = (await client.RetrieveAsync("smp_case", input.CaseId, new ColumnSet("smp_title"), cancellationToken)).ToEntity<SupportCase>();
            var comment = new SupportComment { Name = found.Title, Text = input.Text, Case = found.ToEntityReference() };
            return new AddedComment(await client.CreateAsync(comment, cancellationToken), found.Title);
        });
});

var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);
