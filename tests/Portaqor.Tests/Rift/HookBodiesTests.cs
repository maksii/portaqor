using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Portaqor.Rift;
using Portaqor.Scry;
using Portaqor.TestKit;

namespace Portaqor.Tests.Rift;

/// <summary>The limits of incoming bodies without a server in front that has limits of its own.</summary>
public sealed class HookBodiesTests
{
    private const int Limit = 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    // The length is right, missing, or too small to be true.
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task The_limit_counts_what_arrives(bool? tellsLength)
    {
        var bodies = new HookBodies();

        Assert.Equal(Limit, await ReadAsync(bodies, Limit, tellsLength));
        var error = await Assert.ThrowsAsync<HookRefusedException>(() => ReadAsync(bodies, Limit + 1, tellsLength));

        Assert.Equal((RefusalReason.Size, ErrorCode.TooLarge), (error.Reason, error.Answer.Code));
    }

    [Fact]
    public async Task All_bodies_together_have_a_limit_and_give_their_place_back()
    {
        var bodies = new HookBodies(most: 2 * Limit);
        var ending = new TaskCompletionSource();
        var held = new List<Task<int>> { HoldAsync(), HoldAsync() };

        var error = await Assert.ThrowsAsync<HookRefusedException>(() => ReadAsync(bodies, 1, tellsLength: false));
        Assert.Equal((RefusalReason.Limit, ErrorCode.Unavailable), (error.Reason, error.Answer.Code));

        ending.SetResult();
        await Task.WhenAll(held);
        for (var count = 0; count < 10; count++)
        {
            await Assert.ThrowsAsync<HookRefusedException>(() => ReadAsync(bodies, Limit + 1, tellsLength: false));
            Assert.Equal(Limit, await ReadAsync(bodies, Limit, tellsLength: true));
        }

        Task<int> HoldAsync() => bodies.UseAsync(Request(Limit, true), Limit, null, async body =>
        {
            await ending.Task;
            return body.Length;
        }, Token);
    }

    [Fact]
    public async Task Senders_that_nothing_has_proven_leave_room_for_others()
    {
        // 64 limits: one address has 4, one signing caller 16, all of them together 32.
        var bodies = new HookBodies(most: 64 * Limit);
        var ending = new TaskCompletionSource();
        var held = new List<Task<int>>();

        Assert.Equal(4, await HoldAsManyAsAllowed("signed", "10.0.0.1"));
        // The same address has no more for another caller, and another address has its own.
        Assert.Equal(0, await HoldAsManyAsAllowed("other", "10.0.0.1"));
        foreach (var address in (string[])["10.0.0.2", "10.0.0.3", "10.0.0.4"]) Assert.Equal(4, await HoldAsManyAsAllowed("signed", address));
        Assert.Equal(0, await HoldAsManyAsAllowed("signed", "10.0.0.5"));
        foreach (var address in (string[])["10.0.0.6", "10.0.0.7", "10.0.0.8", "10.0.0.9"]) Assert.Equal(4, await HoldAsManyAsAllowed("other", address));
        Assert.Equal(0, await HoldAsManyAsAllowed("third", "10.0.0.10"));
        // A checked credential has the other half.
        Assert.Equal(32, await HoldAsManyAsAllowed(null, null));

        ending.SetResult();
        await Task.WhenAll(held);
        Assert.Equal(Limit, await ReadAsync(bodies, Limit, tellsLength: true));

        async Task<int> HoldAsManyAsAllowed(string? caller, string? network)
        {
            for (var count = 0; ; count++)
            {
                var read = new TaskCompletionSource();
                var task = bodies.UseAsync(Request(Limit, true), Limit, caller is null ? null : (caller, network!), async body =>
                {
                    read.SetResult();
                    await ending.Task;
                    return body.Length;
                }, Token);
                if (await Task.WhenAny(read.Task, task) == task)
                {
                    await Assert.ThrowsAsync<HookRefusedException>(() => task);
                    return count;
                }

                held.Add(task);
            }
        }
    }

    [Fact]
    public async Task A_genuine_delivery_fits_however_many_unproven_bodies_stall()
    {
        // As in the product: 16 limits for one address, 32 for one signing caller, 64 for all unproven ones, 128 in all.
        var bodies = new HookBodies(most: 128 * Limit);
        var stalled = new List<Stalled>();

        // Many addresses, for one caller and for others, with much more than every share.
        for (var sender = 0; sender < 400; sender++)
        {
            var body = new Stalled(Limit - 1);
            body.Task = bodies.UseAsync(body.Request(Limit), Limit, (sender < 100 ? "caller-0" : $"caller-{sender % 5}", $"10.0.0.{sender % 40}"), read => Task.FromResult(read.Length), body.Token);
            stalled.Add(body);
        }

        // Small ones and large ones, of a sender that only its body proves and of one with a key.
        foreach (var network in (string[])["10.9.9.9", "10.0.0.1"])
            Assert.Equal(200, await bodies.UseAsync(Request(200, true), Limit, ("caller-0", network), read => Task.FromResult(read.Length), Token));
        Assert.Equal(Limit, await ReadAsync(bodies, Limit, tellsLength: true));

        // A large one that keeps coming, while others send more and stop again.
        var slow = new Stalled(0);
        var delivery = bodies.UseAsync(slow.Request(Limit), Limit, ("caller-0", "10.9.9.9"), read => Task.FromResult(read.Length), Token);
        for (var piece = 0; piece < 8; piece++)
        {
            await slow.SendAsync(Limit / 8);
            for (var more = 0; more < 20; more++)
            {
                var body = new Stalled(Limit - 1);
                body.Task = bodies.UseAsync(body.Request(Limit), Limit, ("caller-0", $"10.1.{piece}.{more}"), read => Task.FromResult(read.Length), body.Token);
                stalled.Add(body);
            }
        }

        slow.End();
        Assert.Equal(Limit, await delivery.WaitAsync(TimeSpan.FromSeconds(10), Token));

        foreach (var body in stalled) body.Cancel();
        await Task.WhenAll(stalled.Select(body => body.Task!.ContinueWith(_ => { }, Token))).WaitAsync(TimeSpan.FromSeconds(10), Token);
        // All of it is free again: as much as one caller may hold, held at once.
        Assert.Equal(32, await HeldAtOnceAsync(bodies));
    }

    [Theory]
    // 4 addresses hold the whole share of one caller. So do 20, each with more than one body of the largest size on the way.
    [InlineData(4)]
    [InlineData(20)]
    public async Task A_genuine_delivery_fits_while_unproven_bodies_trickle(int addresses)
    {
        var bodies = new HookBodies(most: 128 * Limit);
        var others = new List<Stalled>();
        void Stranger(int number)
        {
            var body = new Stalled(Limit - 64);
            body.Task = bodies.UseAsync(body.Request(Limit), Limit, ("caller-0", $"10.0.0.{number % addresses}"), read => Task.FromResult(read.Length), body.Token);
            others.Add(body);
        }

        for (var sender = 0; sender < 40; sender++) Stranger(sender);
        var slow = new Stalled(0);
        var delivery = bodies.UseAsync(slow.Request(Limit), Limit, ("caller-0", "10.9.9.9"), read => Task.FromResult(read.Length), Token);
        slow.Task = delivery;
        for (var piece = 0; piece < 8; piece++)
        {
            await slow.SendAsync(Limit / 8);
            // Before the next piece, each of the others that still stands sends a byte, and new ones fill the room.
            foreach (var body in others.ToList()) await body.SendAsync(1);
            for (var more = 0; more < 4; more++) Stranger(more);
        }

        slow.End();
        Assert.Equal(Limit, await delivery.WaitAsync(TimeSpan.FromSeconds(10), Token));
        foreach (var body in others) body.Cancel();
    }

    /// <summary>Complete bodies of one signing caller from four addresses that are still worked on. Returns how many fit.</summary>
    private static async Task<int> HeldAtOnceAsync(HookBodies bodies)
    {
        var ending = new TaskCompletionSource();
        var held = new List<Task<int>>();
        for (var count = 0; ; count++)
        {
            var read = new TaskCompletionSource();
            var task = bodies.UseAsync(Request(Limit, true), Limit, ("after", $"10.2.0.{count % 4}"), async body =>
            {
                read.SetResult();
                await ending.Task;
                return body.Length;
            }, Token);
            if (await Task.WhenAny(read.Task, task) != task)
            {
                held.Add(task);
                continue;
            }

            ending.SetResult();
            await Task.WhenAll(held);
            return count;
        }
    }

    private static Task<int> ReadAsync(HookBodies bodies, int length, bool? tellsLength) => bodies.UseAsync(Request(length, tellsLength), Limit, null, body => Task.FromResult(body.Length), Token);

    private static HttpRequest Request(int length, bool? tellsLength)
    {
        var request = new DefaultHttpContext().Request;
        request.Body = new MemoryStream(new byte[length]);
        request.ContentLength = tellsLength switch { true => length, null => 1, false => null };
        return request;
    }

    /// <summary>A body whose sender sends some of it and then only what <see cref="SendAsync"/> says.</summary>
    private sealed class Stalled : Stream
    {
        private readonly Channel<int> _pieces = Channel.CreateUnbounded<int>();
        private readonly CancellationTokenSource _gone = new();
        private int _left;

        public Stalled(int first)
        {
            if (first > 0) _pieces.Writer.TryWrite(first);
        }

        public Task<int>? Task { get; set; }

        public CancellationToken Token => _gone.Token;

        public void Cancel() => _gone.Cancel();

        public HttpRequest Request(int length)
        {
            var request = new DefaultHttpContext().Request;
            request.Body = this;
            request.ContentLength = length;
            return request;
        }

        /// <summary>Returns when it was taken.</summary>
        public async Task SendAsync(int count)
        {
            _pieces.Writer.TryWrite(count);
            // A body that was given up takes nothing any more.
            await Eventually.TrueAsync(() => (_pieces.Reader.Count == 0 && Volatile.Read(ref _left) == 0) || Task?.IsCompleted == true);
        }

        public void End() => _pieces.Writer.Complete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_left == 0)
            {
                if (!await _pieces.Reader.WaitToReadAsync(cancellationToken)) return 0;
                Volatile.Write(ref _left, _pieces.Reader.TryPeek(out var next) ? next : 0);
                _pieces.Reader.TryRead(out _);
            }

            var count = Math.Min(_left, buffer.Length);
            Volatile.Write(ref _left, _left - count);
            return count;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
