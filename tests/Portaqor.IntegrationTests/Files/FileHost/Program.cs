using System.Net;
using System.Net.Sockets;
using Portaqor;

// The product as a program of its own, for a test that gives it no place to write or that kills it. It has the settings of the test and signs in to its fake Dataverse.
var builder = WebApplication.CreateBuilder(args);

// In a container the test is another machine, and the product accepts plain HTTP only from its own one. So these ports of the test are here too.
foreach (var port in builder.Configuration.GetSection("FileHost:Ports").Get<int[]>() ?? []) Forward(port, builder.Configuration["FileHost:Machine"]!);

builder.AddPortaqor(p =>
{
    p.DataverseToken((request, _) => Task.FromResult(new DataverseToken(builder.Configuration[$"FileHost:{request.Purpose}"]!, DateTimeOffset.UtcNow.AddHours(1))));
    p.Files("case.files", "smp_case").Allow(Rule.Baseline()).Notes(Rule.Baseline()).Can(FileActions.All).Accepts(3, ".pdf");
    p.Job<Import, long>("case.import").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).StartableByPages().AcceptsFile(builder.Configuration.GetValue("FileHost:ImportMb", 20), ".pdf")
        .Handle(async (context, _, cancellationToken) =>
        {
            await using var content = await context.File.OpenReadAsync(cancellationToken);
            var (block, size) = (new byte[81920], 0L);
            while (await content.ReadAsync(block, cancellationToken) is > 0 and var read) size += read;
            return size;
        });
    // For a test that ends this program in the middle of audited work.
    p.Operation<Import, None>("case.hang").OnRecord("smp_case", input => input.RecordId, Privilege.Read).Allow(Rule.Baseline()).RequireAudit()
        .Handle(async (_, _, _) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
            return None.Value;
        });
});
var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);

static void Forward(int port, string machine)
{
    var listener = new TcpListener(IPAddress.Loopback, port);
    listener.Start();
    _ = AcceptAsync();

    async Task AcceptAsync()
    {
        while (true) _ = CopyAsync(await listener.AcceptTcpClientAsync());
    }

    async Task CopyAsync(TcpClient near)
    {
        using (near)
        {
            using var far = new TcpClient();
            try
            {
                await far.ConnectAsync(machine, port);
                await Task.WhenAny(near.GetStream().CopyToAsync(far.GetStream()), far.GetStream().CopyToAsync(near.GetStream()));
            }
            catch (Exception exception) when (exception is IOException or SocketException)
            {
                // Closing the other side tells it.
            }
        }
    }
}

internal sealed record Import(Guid RecordId);
