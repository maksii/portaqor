using System.Net;
using System.Text;
using Portaqor.Tether;

namespace Portaqor.Tests.Tether;

public sealed class DataverseAnswerTests
{
    [Fact]
    public async Task Unused_batch_headers_do_not_need_a_copy_for_each_lookup()
    {
        const int Count = 32;
        var part = $"--batch\r\nContent-Type: application/http\r\n\r\nHTTP/1.1 200 OK\r\nx-extra: {new string('x', 4096)}\r\n"
            + "OData-EntityId-Other: ignored\r\noData-entityId:  first  \r\nOData-EntityId: second\r\nRetry-after:  12\r\n"
            + "content-TYPE: application/json; charset=utf-8\r\n\r\n{\"id\":1}\r\n";
        var body = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(part, Count)) + "--batch--\r\n");
        var least = long.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            response.Content.Headers.ContentType = new("multipart/mixed") { Parameters = { new("boundary", "batch") } };
            var before = GC.GetAllocatedBytesForCurrentThread();
            using var answer = await DataverseAnswer.ReadAsync(response, TimeProvider.System, TestContext.Current.CancellationToken);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.False(answer.IsBroken);
            Assert.Equal(Count, answer.Parts.Count);
            Assert.All(answer.Parts, item =>
            {
                Assert.Equal("first", item.EntityId);
                Assert.Equal(TimeSpan.FromSeconds(12), item.RetryAfter);
                Assert.Equal(1, item.Json!.Value.GetProperty("id").GetInt32());
            });
        }

        Assert.True(least < body.Length, $"Reading {Count} parts allocated {least} bytes.");
    }
}
