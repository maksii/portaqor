using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Portaqor.Configuration;
using Portaqor.Pipeline;

namespace Portaqor.Tests.Pipeline;

/// <summary>The times and the room of answers, against a web server whose writes end when the test says so.</summary>
public sealed class AnswerBodyTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly PortaqorSettings _settings = TestModel.Create(_ => { }, TestModel.Named()).Require().Settings;

    /// <summary>A stream sends small events for a long time, and many of them wait a moment. That is no slow reader.</summary>
    [Fact]
    public async Task Many_small_writes_that_each_wait_a_little_are_not_broken_off()
    {
        var caller = new Caller(this, new AnswerRoom());

        // 20 seconds of waiting in all, twice Live:SlowReader.
        for (var i = 0; i < 1000; i++) await caller.WriteAsync(100, TimeSpan.FromMilliseconds(20));

        Assert.False(caller.IsAborted);
    }

    /// <summary>Each piece of it waits less than one write may, and all of them more than the answer may.</summary>
    [Fact]
    public async Task A_large_answer_that_is_taken_slowly_is_broken_off_in_the_time_for_the_whole()
    {
        var caller = new Caller(this, new AnswerRoom());

        // 10 seconds and 6 for its size. Three pieces of 64 KB at 6 seconds are 18.
        await caller.WriteAsync(200_000, TimeSpan.FromSeconds(6));

        Assert.True(caller.IsAborted);
    }

    /// <summary>A visitor, or whoever calls an endpoint that knows no caller, cannot take the room of those who are signed in.</summary>
    [Fact]
    public void Callers_without_an_owner_hold_no_more_than_the_public_share_together()
    {
        var room = new AnswerRoom(1_000_000, publicPercent: 20);

        for (var i = 1; i <= 10; i++) _ = new Caller(this, room, $"192.0.2.{i}").Begin(90_000);

        Assert.InRange(room.Held, 90_000, 200_000);
        Assert.True(room.TryHold("a contact", 700_000, isPublic: false));
    }

    /// <summary>
    /// On a slow line an answer waits here from its first byte to its last. Before there was a bound, an instance with 1 GiB, of which the runtime
    /// offers three quarters, served 600 readers of 500 KB at once, so the bound must not turn them away.
    /// </summary>
    [Fact]
    public void Many_contacts_who_read_lists_at_once_all_have_room()
    {
        var room = new AnswerRoom(AnswerRoom.ForMemory(768L << 20));

        for (var i = 1; i <= 600; i++) Assert.True(room.TryHold($"contact {i}", 500_000, isPublic: false), $"reader {i}");
    }

    /// <summary>Whoever has one address of IPv6 has all of its network.</summary>
    [Fact]
    public void The_addresses_of_one_IPv6_network_have_one_share()
    {
        var room = new AnswerRoom(1L << 30);

        for (var i = 1; i <= 4; i++) _ = new Caller(this, room, $"2001:db8::{i}").Begin(3_000_000);

        Assert.InRange(room.Held, 3_000_000, 8 << 20);
    }

    // Nothing to dispose here: what a body holds is the room of the test.
#pragma warning disable CA1001
    private sealed class Caller : IHttpRequestLifetimeFeature
#pragma warning restore CA1001
    {
        private readonly AnswerBodyTests _test;
        private readonly Server _server = new();
        private readonly AnswerBody _body;

        public Caller(AnswerBodyTests test, AnswerRoom room, string address = "192.0.2.1")
        {
            _test = test;
            var http = new DefaultHttpContext();
            http.Connection.RemoteIpAddress = IPAddress.Parse(address);
            http.Features.Set<IHttpRequestLifetimeFeature>(this);
            http.Response.Body = Stream.Null;
            _body = new AnswerBody(http, _server, room, test._settings, test._time, NullLogger.Instance);
        }

        public CancellationToken RequestAborted { get; set; }

        public bool IsAborted { get; private set; }

        public void Abort()
        {
            IsAborted = true;
            _server.End();
        }

        /// <summary>A write that the caller does not take yet.</summary>
        public Task<FlushResult> Begin(int bytes) => _body.Writer.WriteAsync(new byte[bytes]).AsTask();

        /// <summary>A write, of which the caller takes each piece after this long.</summary>
        public async Task WriteAsync(int bytes, TimeSpan each)
        {
            var write = Begin(bytes);
            while (!write.IsCompleted)
            {
                _test._time.Advance(each);
                _server.End();
            }

            await write;
        }
    }

    /// <summary>Every write waits until it is ended.</summary>
    private sealed class Server : PipeWriter, IHttpResponseBodyFeature
    {
        private TaskCompletionSource<FlushResult>? _waiting;

        public Stream Stream => System.IO.Stream.Null;

        public PipeWriter Writer => this;

        public void End()
        {
            var ended = _waiting;
            _waiting = null;
            ended?.TrySetResult(default);
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => new((_waiting = new()).Task);

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default) => FlushAsync(cancellationToken);

        public override void Advance(int bytes) { }

        public override Memory<byte> GetMemory(int sizeHint = 0) => new byte[Math.Max(sizeHint, 4096)];

        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public override void CancelPendingFlush() { }

        public override void Complete(Exception? exception = null) { }

        public void DisableBuffering() { }

        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CompleteAsync() => Task.CompletedTask;
    }
}
