using System.Text.Json;
using Xunit;

namespace Portaqor.TestKit.Tests;

public sealed class PageResultTests
{
    [Fact]
    public void The_test_host_reads_large_results_without_an_intermediate_string()
    {
        var value = new string('x', 128 * 1024);
        var job = JsonSerializer.SerializeToElement(new { result = value });
        Assert.Equal(value, PageJob.ReadResult<string>(job));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = PageJob.ReadResult<string>(job);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(value, result);
        Assert.True(bytes < 3 * value.Length, $"Reading a result allocated {bytes} bytes.");
    }

    [Fact]
    public void Missing_and_null_results_keep_their_distinct_error_contracts()
    {
        var empty = JsonElement.Parse("{}");
        Assert.Equal(None.Value, PageJob.ReadResult<None>(empty));
        Assert.ThrowsAny<JsonException>(() => PageJob.ReadResult<string>(empty));
        Assert.Throws<PortaqorTestException>(() => PageJob.ReadResult<string>(JsonElement.Parse("{\"result\":null}")));
    }
}
