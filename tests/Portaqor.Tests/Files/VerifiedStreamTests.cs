using Portaqor.Files;

namespace Portaqor.Tests.Files;

public sealed class VerifiedStreamTests
{
    [Fact]
    public async Task Closing_a_file_asynchronously_closes_the_store_stream_once()
    {
        var content = new StoreStream();
        var stream = new VerifiedStream(content, 0, [], () => new InvalidOperationException());

        await stream.DisposeAsync();
        stream.Dispose();

        Assert.Equal(1, content.Disposals);
    }

    private sealed class StoreStream : MemoryStream
    {
        public int Disposals { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposals++;
            base.Dispose(disposing);
        }
    }
}
