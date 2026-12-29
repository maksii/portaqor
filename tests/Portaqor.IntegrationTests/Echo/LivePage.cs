using System.Diagnostics;
using System.Text.Json;
using Portaqor.TestKit;

namespace Portaqor.IntegrationTests.Echo;

/// <param name="Api">Address of the instance.</param>
/// <param name="Site">Its name in the address.</param>
/// <param name="Portal">Address of the portal, which gives the tokens.</param>
/// <param name="ClientId">Its client ID.</param>
/// <param name="Cookie">Of a contact who has signed in there.</param>
internal sealed record LivePageSettings(Uri Api, string Site, Uri Portal, string ClientId, string Cookie)
{
    /// <summary>Followed from the start.</summary>
    public object[] Scopes { get; init; } = [];

    /// <summary>Followed from the start.</summary>
    public Guid[] Jobs { get; init; } = [];

    public bool SignalR { get; init; }

    /// <summary>Additional information that every call sends.</summary>
    public Dictionary<string, string> Information { get; init; } = [];

    /// <summary>An operation whose result the page shows. It reads it again whenever it is told to, and writes <c>["shows", result]</c>.</summary>
    public (string Operation, object Input)? Shows { get; init; }

    /// <summary>How long a page that had to ask instead waits before it tries a stream again.</summary>
    public TimeSpan StreamAgain { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>A Node process that runs <c>live-page.ts</c>: the browser client of <c>src/client</c> in the hands of a test.</summary>
internal sealed class LivePage : IAsyncDisposable
{
    private readonly Process _process;
    private readonly List<string> _lines = [];
    private int _calls;

    private LivePage(Process process) => _process = process;

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines) return [.. _lines];
        }
    }

    public static LivePage Start(Product product, Guid contact, Uri api, object[] scopes, Guid[] jobs)
    {
        var portal = product.Site.Portal;
        return Start(new LivePageSettings(api, product.Site.Name, portal.Url, portal.ClientId, portal.SignIn(new PortalContact(contact))) { Scopes = scopes, Jobs = jobs });
    }

    public static LivePage Start(LivePageSettings page)
    {
        var settings = JsonSerializer.Serialize(new
        {
            api = page.Api.GetLeftPart(UriPartial.Authority),
            site = page.Site,
            portal = page.Portal.GetLeftPart(UriPartial.Authority),
            clientId = page.ClientId,
            cookie = page.Cookie,
            signalR = page.SignalR,
            information = page.Information,
            scopes = page.Scopes,
            jobs = page.Jobs,
            shows = page.Shows is var (operation, input) ? new { name = operation, input } : null,
            times = new { retry = 50, reconnect = 50, reconnectMost = 200, ready = 1500, poll = 100, streamAgain = page.StreamAgain.TotalMilliseconds },
        });
        return Run("live-page.ts", settings);
    }

    /// <summary>Another script of this folder with the same protocol.</summary>
    /// <param name="script">Its file name.</param>
    /// <param name="settings">JSON, which it gets as its argument.</param>
    public static LivePage Run(string script, string settings)
    {
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(Repository.PathOf("tests", "Portaqor.IntegrationTests", "Echo", script));
        start.ArgumentList.Add(settings);
        var started = new LivePage(new Process { StartInfo = start });
        started._process.OutputDataReceived += (_, line) => started.Add(line.Data);
        started._process.ErrorDataReceived += (_, line) => started.Add(line.Data);
        started._process.Start();
        started._process.BeginOutputReadLine();
        started._process.BeginErrorReadLine();
        return started;
    }

    /// <summary>Calls a method of the client that <c>live-page.ts</c> knows, and returns its result.</summary>
    public async Task<JsonElement> CallAsync(string method, params object?[] values)
    {
        var (isDone, result) = await AskAsync(method, values);
        return isDone ? result : throw new Xunit.Sdk.XunitException($"{method} {values.FirstOrDefault()} failed: {result}");
    }

    /// <summary>The code with which a call is refused.</summary>
    public async Task<string> RefusalAsync(string method, params object?[] values)
    {
        var (isDone, result) = await AskAsync(method, values);
        return !isDone ? result.ToString() : throw new Xunit.Sdk.XunitException($"{method} {values.FirstOrDefault()} was not refused.");
    }

    private async Task<(bool IsDone, JsonElement Result)> AskAsync(string method, object?[] values)
    {
        var number = Interlocked.Increment(ref _calls);
        await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize((object?[])[number, method, .. values], JsonSerializerOptions.Web));
        await _process.StandardInput.FlushAsync();
        string[] starts = [$"[\"done\",{number},", $"[\"failed\",{number},"];
        string? Answer() => Lines.FirstOrDefault(line => starts.Any(start => line.StartsWith(start, StringComparison.Ordinal)));
        await UntilAsync(() => Answer() is not null, $"answer to {method}", TimeSpan.FromSeconds(30));
        var answer = JsonElement.Parse(Answer()!);
        return (answer[0].GetString() == "done", answer[2]);
    }

    public Task UntilAsync(string line, TimeSpan? within = null) => UntilAsync(() => Lines.Contains(line), line, within);

    public async Task UntilAsync(Func<bool> condition, string what, TimeSpan? within = null)
    {
        for (var watch = Stopwatch.StartNew(); !condition(); await Task.Delay(10, TestContext.Current.CancellationToken))
            if (watch.Elapsed > (within ?? TimeSpan.FromSeconds(15)) || _process.HasExited) Assert.Fail($"No {what}. Got:\n{string.Join('\n', Lines.TakeLast(30))}");
    }

    public async ValueTask DisposeAsync()
    {
        _process.StandardInput.Close();
        await _process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        _process.Dispose();
    }

    private void Add(string? line)
    {
        if (line is null) return;
        lock (_lines) _lines.Add(line);
    }
}
