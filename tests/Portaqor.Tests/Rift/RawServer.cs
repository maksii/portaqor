using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Portaqor.Tests.Rift;

/// <summary>Answers one request with exact bytes, for answers that a proper server does not give.</summary>
internal sealed class RawServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Task<string> _run;

    private RawServer(byte[] answer)
    {
        _listener.Start();
        _run = RunAsync(answer);
    }

    public Uri Url => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

    public static Task<RawServer> StartAsync(byte[] answer) => Task.FromResult(new RawServer(answer));

    public Task<string> RequestAsync() => _run.WaitAsync(TimeSpan.FromSeconds(10));

    public ValueTask DisposeAsync()
    {
        _listener.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<string> RunAsync(byte[] answer)
    {
        using var client = await _listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var request = new StringBuilder();
        var buffer = new byte[4096];
        while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var count = await stream.ReadAsync(buffer);
            if (count == 0) break;
            request.Append(Encoding.ASCII.GetString(buffer, 0, count));
        }

        await stream.WriteAsync(answer);
        return request.ToString();
    }
}
