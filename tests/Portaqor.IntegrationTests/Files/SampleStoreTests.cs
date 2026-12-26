using Portaqor.TestKit;
using Sample.Hosting;

namespace Portaqor.IntegrationTests.Files;

/// <summary>The store on a local disk that the sample shows. It must do everything that the built-in one does.</summary>
public sealed class SampleStoreTests(PostgresFixture postgres) : TemporaryFileTests(postgres)
{
    private string _folder = null!;
    private LocalDiskFileStore _store = null!;

    private protected override ITemporaryFileStore? Store => _store;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _folder = Directory.CreateTempSubdirectory("pq-sample-files-").FullName;
        _store = new LocalDiskFileStore(Path.Combine(_folder, "files"));
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private protected override async Task AssertNothingIsLeftAsync(TestFiles files)
    {
        await base.AssertNothingIsLeftAsync(files);
        Assert.Empty(Directory.GetFiles(Path.Combine(_folder, "files")));
    }
}
