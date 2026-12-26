using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Portaqor.Configuration;
using Portaqor.Definitions;
using Portaqor.Scry;

namespace Portaqor.Tether;

/// <summary>
/// The tokens of both application users of every environment, from the host's code. Each one is kept until shortly before its end and renewed once for
/// everybody. Singleton, safe for concurrent use. A token is never logged and never stored.
/// </summary>
internal sealed partial class DataverseTokens(Registrations registrations, IRedactor redactor, TimeProvider time, ILogger<DataverseTokens> logger)
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<(EnvironmentRuntime, DataversePurpose), Entry> _entries = new();

    /// <summary>Throws <see cref="ErrorCode.Unavailable"/> when the host's code gives no usable token.</summary>
    public async ValueTask<string> GetAsync(EnvironmentRuntime environment, DataversePurpose purpose, CancellationToken cancellationToken)
    {
        var entry = _entries.GetOrAdd((environment, purpose), static _ => new Entry());
        Task<DataverseToken> renewal;
        lock (entry)
        {
            var now = time.GetUtcNow();
            if (entry.Token is { } token && now < entry.RenewAt) return token.Value;
            entry.Renewal ??= RenewAsync(entry, environment, purpose);
            renewal = entry.Renewal;
            // The old token still works, so nobody waits for the new one.
            if (entry.Token is { } old && now < old.ExpiresOn - TimeSpan.FromSeconds(30))
            {
                _ = renewal.ContinueWith(static failed => failed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                return old.Value;
            }
        }

        // Whoever gives up must not end the renewal for the others.
        return (await renewal.WaitAsync(cancellationToken)).Value;
    }

    /// <summary>Dataverse refused this token. The next request gets a new one.</summary>
    public void Forget(EnvironmentRuntime environment, DataversePurpose purpose, string token)
    {
        if (!_entries.TryGetValue((environment, purpose), out var entry)) return;
        lock (entry)
        {
            if (entry.Token?.Value == token) entry.Token = null;
        }
    }

    private async Task<DataverseToken> RenewAsync(Entry entry, EnvironmentRuntime environment, DataversePurpose purpose)
    {
        // Leaves the lock of the caller first. The code of the host can work synchronously for a while.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            using var limit = new CancellationTokenSource(TimeLimit, time);
            var token = await registrations.GetDataverseToken(new DataverseTokenRequest(environment.Name, environment.Url, purpose), limit.Token).WaitAsync(limit.Token);
            var now = time.GetUtcNow();
            if (token is null || string.IsNullOrWhiteSpace(token.Value) || token.Value.Any(char.IsWhiteSpace) || token.ExpiresOn <= now)
                throw new InvalidOperationException("DataverseToken returned an empty or expired token.");
            lock (entry)
            {
                entry.Token = token;
                // A token with a short life is renewed after half of it.
                var life = token.ExpiresOn - now;
                entry.RenewAt = token.ExpiresOn - (life > RenewBefore * 2 ? RenewBefore : life / 2);
                entry.Renewal = null;
            }

            return token;
        }
        catch (Exception exception)
        {
            LogFailed(logger, environment.Name, purpose, redactor.Describe(exception));
            lock (entry)
            {
                entry.Renewal = null;
                // The old token stays in use. Another attempt with every request would only disturb.
                entry.RenewAt = time.GetUtcNow() + TimeSpan.FromSeconds(30);
            }

            throw new PortaqorException(ErrorCode.Unavailable, $"There is no token for Dataverse ({environment.Name}, {purpose}).", exception) { RetryAfter = TimeSpan.FromSeconds(5) };
        }
    }

    private sealed class Entry
    {
        public DataverseToken? Token { get; set; }

        public DateTimeOffset RenewAt { get; set; }

        public Task<DataverseToken>? Renewal { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The host's code gave no token for the Dataverse environment {Environment} ({Purpose}): {Error}")]
    private static partial void LogFailed(ILogger logger, string environment, DataversePurpose purpose, string error);
}
