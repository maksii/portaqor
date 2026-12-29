using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Portaqor.Storage;

/// <summary>
/// Sends hints and hands received ones to the subscribers. It needs no hosted service, so hints also leave in a command.
/// <see cref="ChangeListener"/> brings the hints of other instances.
/// </summary>
internal sealed partial class ChangeSignal(IDatabase database, ILogger<ChangeSignal> logger) : IChangeSignal, IThreadPoolWorkItem, IAsyncDisposable, IDisposable
{
    /// <summary>The channel of LISTEN and NOTIFY.</summary>
    public const string Channel = "portaqor";

    // More are only possible while the database is away. A lost hint costs one round of asking.
    private const int MostWaiting = 10_000;
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(20);

    private readonly Lock _lock = new();
    private readonly HashSet<string> _outgoing = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Delivery> _incoming = new();
    private volatile Subscription[] _subscriptions = [];
    private Task _sending = Task.CompletedTask;
    private NpgsqlConnection? _bell;
    private volatile int _bellProcess;
    private int _isDelivering;
    private bool _isConnected;
    private bool _isSending;
    private bool _isDisposed;

    public void Ring(string hint)
    {
        Deliver(new Delivery(null, hint));
        lock (_lock)
        {
            if (_isDisposed || _outgoing.Count >= MostWaiting) return;
            _outgoing.Add(hint);
            if (_isSending) return;
            _isSending = true;
            // The trace of whoever rings has nothing to do with what is sent here.
            using (ExecutionContext.SuppressFlow()) _sending = Task.Run(SendAsync);
        }
    }

    public IDisposable Subscribe(string prefix, Action<string> receive, Action? connected = null)
    {
        var subscription = new Subscription(this, prefix, receive, connected);
        lock (_lock)
        {
            _subscriptions = [.. _subscriptions, subscription];
            // The connect that is already over counts as the first one for this subscriber.
            if (_isConnected && connected is not null) Deliver(new Delivery([subscription], null));
        }

        return subscription;
    }

    /// <summary>A notification arrived.</summary>
    /// <param name="hint">Its text.</param>
    /// <param name="process">The server process that sent it. The own hints were delivered when they were rung.</param>
    internal void Receive(string hint, int process)
    {
        if (process != _bellProcess) Deliver(new Delivery(null, hint));
    }

    /// <summary>The listener has a new connection, or has lost it.</summary>
    internal void SetConnected(bool isConnected)
    {
        lock (_lock)
        {
            _isConnected = isConnected;
            // Later subscribers get their own initial callback. Including them again when this
            // delivery runs would clear a cache they may have just populated.
            if (isConnected) Deliver(new Delivery(_subscriptions, null));
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lock) _isDisposed = true;
        // The last hints of a command or of the shutdown.
        await _sending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Dispose();
    }

    public void Dispose()
    {
        lock (_lock) _isDisposed = true;
        _bell?.Dispose();
    }

    private void Deliver(Delivery delivery)
    {
        if (_incoming.Count >= MostWaiting) return;
        _incoming.Enqueue(delivery);
        if (Interlocked.Exchange(ref _isDelivering, 1) == 0) ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    /// <summary>Delivers everything that waits. At most one thread is here, so a subscriber gets one call after the other.</summary>
    void IThreadPoolWorkItem.Execute()
    {
        do
        {
            while (_incoming.TryDequeue(out var delivery))
            {
                foreach (var subscription in delivery.Recipients ?? _subscriptions) Call(subscription, delivery.Hint);
            }

            Interlocked.Exchange(ref _isDelivering, 0);
        }
        while (!_incoming.IsEmpty && Interlocked.Exchange(ref _isDelivering, 1) == 0);
    }

    private void Call(Subscription subscription, string? hint)
    {
        try
        {
            if (hint is null) subscription.Connected?.Invoke();
            else if (hint.StartsWith(subscription.Prefix, StringComparison.Ordinal)) subscription.Receive(hint[subscription.Prefix.Length..]);
        }
        catch (Exception exception)
        {
            LogSubscriberFailed(logger, subscription.Prefix, exception);
        }
    }

    /// <summary>Runs until nothing waits. The first hint leaves at once, and what comes meanwhile leaves together.</summary>
    private async Task SendAsync()
    {
        NpgsqlConnection? returned = null;
        var isDone = false;
        try
        {
            while (true)
            {
                string[] hints;
                lock (_lock)
                {
                    if (_outgoing.Count == 0)
                    {
                        // Detach under the lock before another sender starts. Keep the PID until the next burst
                        // so a delayed notification of our own is still recognized after the connection returns.
                        (returned, _bell) = (_bell, null);
                        (_isSending, isDone) = (false, true);
                        return;
                    }

                    hints = [.. _outgoing];
                    _outgoing.Clear();
                }

                // Even a connection just rented from the pool may have broken while idle. Retry a broken send once.
                if (await NeedsRetryAsync(hints)) await NeedsRetryAsync(hints);
                await Task.Delay(Pause);
            }
        }
        finally
        {
            // Whatever ends it, the next hint starts another one. Not after the last hint, when another one can have started.
            if (!isDone)
            {
                lock (_lock)
                {
                    (returned, _bell) = (_bell, null);
                    _isSending = false;
                }
            }

            if (returned is not null) await returned.DisposeAsync();
        }
    }

    private async Task<bool> NeedsRetryAsync(string[] hints)
    {
        try
        {
            if (_bell is null)
            {
                _bell = await database.OpenAsync(CancellationToken.None);
                // Behind a pooler every transaction can have another process, and the number of the connection is made up.
                await using var ask = new NpgsqlCommand("SELECT pg_backend_pid()", _bell) { CommandTimeout = 5 };
                var process = (int)(await ask.ExecuteScalarAsync())!;
                _bellProcess = process == _bell.ProcessID ? process : 0;
            }

            await using var batch = new NpgsqlBatch(_bell)
            {
                Timeout = 5,
                BatchCommands =
                {
                    // Notifying transactions wait for each other until the commit is on disk.
                    new NpgsqlBatchCommand("SELECT set_config('synchronous_commit', 'off', true)"),
                    new NpgsqlBatchCommand($"SELECT pg_notify('{Channel}', h) FROM unnest($1::text[]) h") { Parameters = { new NpgsqlParameter<string[]> { TypedValue = hints } } },
                },
            };
            await batch.ExecuteNonQueryAsync();
            return false;
        }
        // Every failure, also one that nobody foresaw: a broken connection can fail as "not open", and sending must go on with another.
        catch (Exception exception)
        {
            if (exception is NpgsqlException or PortaqorException || DatabaseErrors.IsLostConnection(exception)) LogNotSent(logger, hints.Length);
            else LogBroken(logger, hints.Length, exception.GetType().Name);
            _bellProcess = 0;
            if (_bell is not { } broken) return false;
            _bell = null;
            await broken.DisposeAsync();
            return true;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Count} hints for the other instances could not be sent. They find the news when they ask the database.")]
    private static partial void LogNotSent(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} hints for the other instances could not be sent: {Error}. Another connection is used for the next ones.")]
    private static partial void LogBroken(ILogger logger, int count, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "The receiver of the hint '{Prefix}' failed.")]
    private static partial void LogSubscriberFailed(ILogger logger, string prefix, Exception exception);

    /// <param name="Recipients">The subscribers at connection time. Ordinary hints use the current list.</param>
    /// <param name="Hint">Null: the listener has connected.</param>
    private readonly record struct Delivery(Subscription[]? Recipients, string? Hint);

    private sealed class Subscription(ChangeSignal signal, string prefix, Action<string> receive, Action? connected) : IDisposable
    {
        private Action? _connected = connected;

        public string Prefix => prefix;

        public Action<string> Receive => receive;

        public Action? Connected => Volatile.Read(ref _connected);

        public void Dispose()
        {
            // A queued connection may still hold the previous list.
            Volatile.Write(ref _connected, null);
            lock (signal._lock) signal._subscriptions = [.. signal._subscriptions.Where(other => other != this)];
        }
    }
}
