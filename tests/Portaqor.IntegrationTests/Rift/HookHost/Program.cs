// The product with one caller, as a program that a test can end at any moment. The test gives all settings.
using Portaqor;

var builder = WebApplication.CreateBuilder(args);
builder.AddPortaqor(p =>
{
    p.DataverseToken((request, _) => Task.FromResult(new DataverseToken(builder.Configuration[$"Test:{request.Purpose}"]!, DateTimeOffset.UtcNow.AddHours(1))));
    p.Caller("erp", CallerSignIn.ApiKey("X-Key")).Event<Order>("order").EventId(order => order.Id).Handle((_, _, _) => Task.CompletedTask);
});
var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);

internal sealed record Order(string Id);
