using Microsoft.Extensions.DependencyInjection;
using Portaqor.Files;
using Portaqor.Hosting;
using Portaqor.TestKit;

namespace Portaqor.Tests.Files;

public sealed class FilesCheckTests
{
    [Fact]
    public async Task A_required_scanner_that_is_missing_stops_the_start()
    {
        Assert.Contains("RequireScanner", Assert.Single(await ErrorsAsync(isScanned: false, 1, ("Portaqor:Files:RequireScanner", "true"))), StringComparison.Ordinal);
        Assert.Empty(await ErrorsAsync(isScanned: true, 1, ("Portaqor:Files:RequireScanner", "true")));
        Assert.Empty(await ErrorsAsync(isScanned: false, 1));
    }

    [Fact]
    public async Task With_a_scanner_every_file_has_to_fit_into_temporary_storage()
    {
        Assert.Empty(await ErrorsAsync(isScanned: false, 60));
        Assert.Empty(await ErrorsAsync(isScanned: true, 25));
        Assert.Contains("Files:MaxMb (25 MB)", Assert.Single(await ErrorsAsync(isScanned: true, 60)), StringComparison.Ordinal);
        Assert.Contains("which is 20 MB", Assert.Single(await ErrorsAsync(isScanned: true, 25, ("Portaqor:Files:PerContactMb", "20"))), StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<string>> ErrorsAsync(bool isScanned, int maxMb, params (string Key, string? Value)[] settings)
    {
        var services = new ServiceCollection();
        if (isScanned) services.AddSingleton<IFileScanner, Scanner>();
        var valid = TestModel.Create(
            p => p.Operation<None, None>("import").WithoutRecord("test").Allow(Rule.SignedIn()).AcceptsFile(maxMb, ".pdf").Handle((_, _, _) => Task.FromResult(None.Value)), null, settings).Require();
        await using var provider = services.BuildServiceProvider();
        var report = new StartupReport();
        await new FilesCheck(provider.GetRequiredService<IServiceProviderIsService>(), valid.Settings, valid.Registrations).CheckAsync(report, TestContext.Current.CancellationToken);
        return report.Errors;
    }

    private sealed class Scanner : IFileScanner
    {
        public Task<bool> IsCleanAsync(IncomingFile file, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
