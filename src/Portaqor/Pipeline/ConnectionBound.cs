using System.Buffers;
using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Portaqor.Configuration;
using Portaqor.Hosting;

namespace Portaqor.Pipeline;

/// <summary>
/// How many connections an instance holds at once. When calls arrive faster than the processor answers them, the waiting ones stay on their
/// connections, about 35 KB each, until the platform ends the process for lack of memory. They wait in front of the request pipeline, so
/// only the web server can bound them. The bound follows from the memory that the process may use, so there is no setting of Portaqor.
/// <para>
/// The web server closes what is above the bound. Before that, from half of it on, <see cref="ConnectionGate"/> answers a new connection
/// itself, so that a caller learns when to come again and the health checks of a full instance are still answered. Half, because with more
/// callers than the processor serves, a refused connection waits its turn as the others do: with seven eighths served, the other eighth was
/// always full and health checks were closed with the rest. With half, the queue is shorter and more calls are answered.
/// </para>
/// </summary>
internal static class ConnectionBound
{
    /// <summary>
    /// One connection for each of these bytes: at 512 MB, of which the runtime offers three quarters, that is 4,096. Measured there: with that
    /// many the process lived, with 8,192 the platform ended it.
    /// </summary>
    private const long BytesForEach = 96 * 1024;

    /// <summary>Also a very small machine takes this many.</summary>
    private const long Least = 1024;

    /// <param name="memory">Bytes that the runtime may use. In a container, a part of its limit.</param>
    public static long For(long memory) => Math.Max(Least, memory / BytesForEach);

    /// <summary>How many connections are served as usual. The other half is for those that are only told to come again.</summary>
    public static long Served(long bound) => bound / 2;

    /// <summary>How many live streams leave a quarter of the served connections to calls.</summary>
    public static long StreamRoom(long bound) => Served(bound) * 3 / 4;
}

/// <summary>
/// Sets the bound of <see cref="ConnectionBound"/> and puts a <see cref="ConnectionGate"/> in front of every endpoint. It runs before every
/// other setting of the web server, so a limit of the host stays and endpoints that the host adds have the gate. A host that calls
/// <see cref="KestrelServerOptions.ConfigureEndpointDefaults"/> itself replaces the gate, and keeps the bound.
/// </summary>
internal sealed class ConnectionBoundSetup(IServiceProvider services) : IConfigureOptions<KestrelServerOptions>
{
    public void Configure(KestrelServerOptions options)
    {
        options.Limits.MaxConcurrentConnections ??= ConnectionBound.For(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        ConnectionGate? gate = null;
        options.ConfigureEndpointDefaults(endpoint =>
        {
            // One for all endpoints, because the bound is one for the whole server. Services are asked for when a connection needs them.
            gate ??= new ConnectionGate(
                () => options.Limits.MaxConcurrentConnections, () => services.GetRequiredService<StartupService>().TakesCalls,
                () => services.GetRequiredService<StartupService>().HasStarted, services.GetRequiredService<ILogger<ConnectionGate>>(), services.GetRequiredService<TimeProvider>());
            endpoint.Use(gate.Use);
        });
    }
}

/// <summary>
/// What happens to a new connection while the instance serves as many as it takes: it gets one fixed answer for its first line and is closed.
/// Nothing on it reaches the application, so no second request can pass behind a health check. The first line of HTTP/1.x is all that is
/// read; a connection with TLS or HTTP/2 is closed without an answer.
/// </summary>
internal sealed partial class ConnectionGate(Func<long?> bound, Func<bool> takesCalls, Func<bool> hasStarted, ILogger<ConnectionGate> logger, TimeProvider time)
{
    private const int LongestLine = 1024;
    private const int MostReadAway = 64 * 1024;

    /// <summary>For the whole exchange with one refused connection.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);

    private static readonly byte[] Full = Answer("503 Service Unavailable", $"Retry-After: {((int)ErrorMapper.UsualPause.TotalSeconds).ToString(CultureInfo.InvariantCulture)}\r\n");
    private static readonly byte[] Healthy = Answer("200 OK", "Cache-Control: no-store\r\n");
    private static readonly byte[] NotReady = Answer("503 Service Unavailable", "Cache-Control: no-store\r\n");

    private long _held;
    private long _unlogged;
    private long _loggedAt;

    public ConnectionDelegate Use(ConnectionDelegate next) => async connection =>
    {
        if (bound() is not { } most)
        {
            await next(connection);
            return;
        }

        if (Interlocked.Increment(ref _held) <= ConnectionBound.Served(most))
        {
            try
            {
                await next(connection);
            }
            finally
            {
                Interlocked.Decrement(ref _held);
            }

            return;
        }

        Interlocked.Decrement(ref _held);
        await RefuseAsync(connection, most);
    };

    private static byte[] Answer(string status, string headers) =>
        Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{headers}Content-Length: 0\r\nConnection: close\r\n\r\n");

    private async Task RefuseAsync(ConnectionContext connection, long most)
    {
        using var late = new CancellationTokenSource(LongestWait, time);
        var input = connection.Transport.Input;
        var isCounted = false;
        try
        {
            byte[]? answer;
            while (true)
            {
                var read = await input.ReadAsync(late.Token);
                if (TryDecide(read.Buffer, out answer))
                {
                    input.AdvanceTo(read.Buffer.End);
                    break;
                }

                input.AdvanceTo(read.Buffer.Start, read.Buffer.End);
                if (read.IsCompleted) break;
            }

            if (answer != Healthy && answer != NotReady)
            {
                isCounted = true;
                Count(answer is null ? "closed" : "503", most);
            }

            if (answer is null) return;
            await connection.Transport.Output.WriteAsync(answer, late.Token);
            // What has arrived of the request is read away, because closing with unread bytes resets the connection and can lose the answer. It is
            // not waited for: a caller that is slow to close would keep the place that the next one, or a health check, needs.
            for (long away = 0; away <= MostReadAway && input.TryRead(out var more);)
            {
                away += more.Buffer.Length;
                input.AdvanceTo(more.Buffer.End);
                if (more.IsCompleted || more.Buffer.IsEmpty) break;
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ConnectionResetException or IOException)
        {
            // Too slow, or gone.
            if (!isCounted) Count("closed", most);
        }
    }

    /// <summary>False while the first line has not arrived. Without an answer the connection is closed.</summary>
    private bool TryDecide(in ReadOnlySequence<byte> buffer, out byte[]? answer)
    {
        answer = null;
        if (buffer.IsEmpty) return false;
        // Every method of HTTP/1.x is in capital letters. A TLS handshake is not.
        if (buffer.FirstSpan[0] is < (byte)'A' or > (byte)'Z') return true;

        Span<byte> start = stackalloc byte[LongestLine];
        var length = (int)Math.Min(buffer.Length, LongestLine);
        buffer.Slice(0, length).CopyTo(start);
        var end = start[..length].IndexOf("\r\n"u8);
        if (end < 0) return length == LongestLine;

        ReadOnlySpan<byte> line = start[..end];
        // The preface of HTTP/2 ends in HTTP/2.0.
        if (!line.EndsWith(" HTTP/1.1"u8) && !line.EndsWith(" HTTP/1.0"u8)) return true;
        var request = line[..^" HTTP/1.1".Length];
        answer = HealthResponse(request);
        return true;
    }

    private byte[] HealthResponse(ReadOnlySpan<byte> request)
    {
        if (request.SequenceEqual("GET /health/live"u8)) return Healthy;
        if (request.SequenceEqual("GET /health/ready"u8)) return takesCalls() ? Healthy : NotReady;
        if (request.SequenceEqual("GET /health/started"u8)) return hasStarted() ? Healthy : NotReady;
        return Full;
    }

    private void Count(string answer, long most)
    {
        Refused.Add(1, new KeyValuePair<string, object?>("answer", answer));
        Interlocked.Increment(ref _unlogged);
        var now = time.GetTimestamp();
        var last = Interlocked.Read(ref _loggedAt);
        if ((last == 0 || time.GetElapsedTime(last, now) >= LogEvery) && Interlocked.CompareExchange(ref _loggedAt, now, last) == last)
            LogFull(logger, Interlocked.Exchange(ref _unlogged, 0), ConnectionBound.Served(most));
    }

    private static readonly System.Diagnostics.Metrics.Counter<long> Refused = Scry.Telemetry.Meter.CreateCounter<long>(
        "portaqor.connections.refused", "{connection}", "New connections that were answered with 503 or closed, because the instance serves as many as it takes.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "The instance serves as many connections as it takes, {Served}. {Count} new ones were refused since the last such line.")]
    private static partial void LogFull(ILogger logger, long count, long served);
}

/// <summary>Says at the start when the live streams that are allowed would leave too few connections to calls.</summary>
internal sealed class StreamRoomCheck(PortaqorModel model, IOptions<KestrelServerOptions> web) : IStartupCheck
{
    public int Order => 60;

    public Task CheckAsync(StartupReport report, CancellationToken cancellationToken)
    {
        if (model.Problems.Count > 0 || web.Value.Limits.MaxConcurrentConnections is not { } bound) return Task.CompletedTask;
        var (streams, room) = (model.Settings.Live.StreamsPerInstance, ConnectionBound.StreamRoom(bound));
        if (streams > room)
        {
            report.Warning(string.Create(CultureInfo.InvariantCulture,
                $"Portaqor:Live:StreamsPerInstance is {streams}, but this instance serves {ConnectionBound.Served(bound)} connections, live streams included. With room for calls that is {room} streams. Give the instance more memory, or set {room} or less."));
        }

        return Task.CompletedTask;
    }
}
