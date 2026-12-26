using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Portaqor.IntegrationTests.Storage;

/// <summary>
/// Passes a connection to PostgreSQL through, and cuts it on demand: after PostgreSQL has worked and before its answer arrives, before the
/// request arrives, or while PostgreSQL still works. It can also make the way slow.
/// </summary>
internal sealed class CutConnection : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly int _target;
    private readonly Task _accepting;
    private int _cutRequests;
    private int _cutAnswers;
    private int _passAnswers;
    private int _dropClients;
    private volatile bool _isDown;
    private volatile Func<string, bool>? _cutAnswerTo;
    private long _delayTicks;

    public CutConnection(int target)
    {
        _target = target;
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The next answers are thrown away and their connections closed.</summary>
    /// <param name="count">How many.</param>
    /// <param name="after">So many arrive before. A COPY has two answers, and only the second says that the rows are stored.</param>
    public void CutAnswers(int count, int after = 0)
    {
        Volatile.Write(ref _passAnswers, after);
        Volatile.Write(ref _cutAnswers, count);
    }

    /// <summary>
    /// The answer to the next request that fits is thrown away and its connection closed, so after PostgreSQL has done what it asked. With automatic
    /// preparation a text travels only the first times that it runs.
    /// </summary>
    public void CutAnswerTo(Func<string, bool> fits) => _cutAnswerTo = fits;

    /// <summary>False while <see cref="CutAnswerTo"/> still waits for its request.</summary>
    public bool HasCutAnswer => _cutAnswerTo is null;

    /// <summary>True for a request that stores an audit entry or its outcome.</summary>
    public static bool StoresAudit(string request) =>
        request.Contains("INSERT INTO portaqor.audit_entry", StringComparison.Ordinal) || request.Contains("UPDATE portaqor.audit_entry SET outcome", StringComparison.Ordinal);

    /// <summary>The next requests never arrive, and their connections are closed.</summary>
    public void CutRequests(int count) => Volatile.Write(ref _cutRequests, count);

    /// <summary>The next requests arrive, but their client is cut off at once. PostgreSQL goes on, because its side stays open.</summary>
    public void DropClients(int count) => Volatile.Write(ref _dropClients, count);

    /// <summary>Changes what PostgreSQL answers, in place.</summary>
    public Action<Span<byte>>? ChangeAnswers { get; init; }

    /// <summary>Each piece waits this long on its way, in both directions.</summary>
    public TimeSpan Delay
    {
        get => new(Volatile.Read(ref _delayTicks));
        set => Volatile.Write(ref _delayTicks, value.Ticks);
    }

    /// <summary>While true, new connections are closed at once and the open ones with their next request, as if PostgreSQL were away.</summary>
    public bool IsDown
    {
        get => _isDown;
        set => _isDown = value;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        // Only then the listener: a loop that has just taken a connection would ask a stopped one for the next.
        await _accepting;
        _listener.Stop();
        _stop.Dispose();
    }

    private static bool Take(ref int count)
    {
        if (Volatile.Read(ref count) <= 0) return false;
        return Interlocked.Decrement(ref count) >= 0;
    }

    private async Task AcceptAsync()
    {
        var running = new List<Task>();
        try
        {
            while (true) running.Add(PassAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            await Task.WhenAll(running);
        }
    }

    private async Task PassAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                if (!_isDown) await PassToServerAsync(client);
            }
            catch (Exception exception) when (exception is SocketException || _stop.IsCancellationRequested)
            {
                // PostgreSQL cannot be reached, or the test ends. The client sees a closed connection.
            }
        }
    }

    private async Task PassToServerAsync(TcpClient client)
    {
        using (var server = new TcpClient())
        using (var end = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            await server.ConnectAsync(IPAddress.Loopback, _target, _stop.Token);
            // Before any copying, because DropAsync can close the client before the second line.
            var (near, far) = (client.GetStream(), server.GetStream());
            var isAnswerUnwanted = false;
            var requests = CopyAsync(near, far, IsRequestCut, DropAsync, () => Delay, end.Token);
            var answers = CopyAsync(far, near, IsAnswerCut, () => Task.CompletedTask, () => Delay, end.Token);
            await Task.WhenAny(requests, answers);
            await end.CancelAsync();

            bool IsRequestCut(Memory<byte> request)
            {
                if (_isDown || Take(ref _cutRequests)) return true;
                if (_cutAnswerTo is { } fits && fits(Encoding.UTF8.GetString(request.Span)))
                {
                    _cutAnswerTo = null;
                    Volatile.Write(ref isAnswerUnwanted, true);
                }

                return false;
            }

            bool IsAnswerCut(Memory<byte> answer)
            {
                if (Volatile.Read(ref isAnswerUnwanted)) return true;
                ChangeAnswers?.Invoke(answer.Span);
                return Volatile.Read(ref _cutAnswers) > 0 && !Take(ref _passAnswers) && Take(ref _cutAnswers);
            }

            async Task DropAsync()
            {
                if (!Take(ref _dropClients)) return;
                client.Close();
                await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
            }
        }
    }

    private static async Task CopyAsync(
        NetworkStream from, NetworkStream to, Func<Memory<byte>, bool> cut, Func<Task> afterwards, Func<TimeSpan> delay, CancellationToken cancellationToken)
    {
        var buffer = new byte[65_536];
        try
        {
            while (await from.ReadAsync(buffer, cancellationToken) is > 0 and var count)
            {
                if (cut(buffer.AsMemory(0, count))) return;
                if (delay() is var wait && wait > TimeSpan.Zero) await Task.Delay(wait, cancellationToken);
                await to.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                await afterwards();
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // One side is gone. The caller closes the other.
        }
    }
}
