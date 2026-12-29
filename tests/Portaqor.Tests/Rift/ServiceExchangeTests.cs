using Microsoft.Extensions.Time.Testing;
using Portaqor.Calls;
using Portaqor.Rift;

namespace Portaqor.Tests.Rift;

/// <summary>A service answer outlives the request for its headers. Every read has its own cancellation and the common time limit.</summary>
public sealed class ServiceExchangeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_a_read_does_not_change_the_token_of_a_later_read(bool withRequestToken)
    {
        var time = new FakeTimeProvider();
        using var request = new CancellationTokenSource();
        using var read = new CancellationTokenSource();
        using var slots = new SemaphoreSlim(0, 1);
        using var exchange = new ServiceExchange(slots, TimeSpan.FromSeconds(10), time, request.Token);
        using var body = new MemoryStream([1, 2]);
        await using var answer = new LimitedStream(body, 3, exchange, "test", new CallTimings(time));
        var buffer = new byte[1];

        var stop = withRequestToken ? request : read;
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer.ReadAsync(buffer, stop.Token).AsTask());

        Assert.Equal(1, await answer.ReadAsync(buffer, CancellationToken.None));
        Assert.Equal(1, buffer[0]);
        time.Advance(TimeSpan.FromSeconds(11));
        var failure = await Assert.ThrowsAsync<PortaqorException>(() => answer.ReadAsync(buffer, CancellationToken.None).AsTask());
        Assert.Equal(ErrorCode.Unavailable, failure.Code);
        Assert.Equal(1, slots.CurrentCount);
    }
}
