using System.Threading.Channels;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Transport;

public class FailoverTransportTests
{
    private sealed class TestMemoryTransport : ITransport
    {
        private readonly Channel<TransportFrame> _inbound = Channel.CreateUnbounded<TransportFrame>();
        private TestMemoryTransport? _peer;
        private int _closed;

        public TestMemoryTransport(TransportKind kind)
        {
            Kind = kind;
        }

        public TransportKind Kind { get; }

        public bool Blackholed { get; set; }

        public bool Closed => Volatile.Read(ref _closed) != 0;

        public void Link(TestMemoryTransport peer)
        {
            _peer = peer;
            peer._peer = this;
        }

        public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
        {
            if (Closed || Blackholed)
            {
                if (Closed)
                {
                    throw new ObjectDisposedException(nameof(TestMemoryTransport));
                }

                return Task.CompletedTask;
            }

            var target = _peer ?? throw new IOException("Transport is not linked.");
            target._inbound.Writer.TryWrite(new TransportFrame.Text(text));
            return Task.CompletedTask;
        }

        public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            if (Closed || Blackholed)
            {
                if (Closed)
                {
                    throw new ObjectDisposedException(nameof(TestMemoryTransport));
                }

                return Task.CompletedTask;
            }

            var target = _peer ?? throw new IOException("Transport is not linked.");
            target._inbound.Writer.TryWrite(new TransportFrame.Binary(data.ToArray()));
            return Task.CompletedTask;
        }

        public async Task<TransportFrame?> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return await _inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public Task CloseAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _inbound.Writer.TryComplete();
                _peer?.CompleteFromPeer();
            }

            return Task.CompletedTask;
        }

        private void CompleteFromPeer()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                _inbound.Writer.TryComplete();
            }
        }

        public void DisconnectBoth()
        {
            _ = CloseAsync();
            if (_peer is not null)
            {
                _ = _peer.CloseAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    private static (FailoverTransport A, FailoverTransport B, TestMemoryTransport PrimaryA, TestMemoryTransport PrimaryB, TestMemoryTransport FallbackA, TestMemoryTransport FallbackB) CreatePair(TimeSpan? timeout = null)
    {
        var primaryA = new TestMemoryTransport(TransportKind.DirectUdp);
        var primaryB = new TestMemoryTransport(TransportKind.DirectUdp);
        primaryA.Link(primaryB);
        var fallbackA = new TestMemoryTransport(TransportKind.Relay);
        var fallbackB = new TestMemoryTransport(TransportKind.Relay);
        fallbackA.Link(fallbackB);
        var a = new FailoverTransport(primaryA, fallbackA, timeout ?? TimeSpan.FromMilliseconds(300));
        var b = new FailoverTransport(primaryB, fallbackB, timeout ?? TimeSpan.FromMilliseconds(300));
        return (a, b, primaryA, primaryB, fallbackA, fallbackB);
    }

    [Fact]
    public async Task FramesRoundTripOverPrimaryWithoutFallback()
    {
        var pair = CreatePair();
        await using var _a = pair.A;
        await using var _b = pair.B;

        Assert.Equal(TransportKind.DirectUdp, pair.A.Kind);
        await pair.A.SendTextAsync("hello");
        var text = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("hello", Assert.IsType<TransportFrame.Text>(text).Value);

        var payload = new byte[] { 1, 2, 3, 4 };
        await pair.A.SendBinaryAsync(payload);
        var binary = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(payload, Assert.IsType<TransportFrame.Binary>(binary).Data);

        await pair.B.SendBinaryAsync(new byte[] { 5, 6 });
        var reply = await pair.A.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new byte[] { 5, 6 }, Assert.IsType<TransportFrame.Binary>(reply).Data);

        Assert.False(pair.A.IsUsingFallback);
        Assert.False(pair.B.IsUsingFallback);
    }

    [Fact]
    public async Task PrimaryBlackhole_ReplaysUnackedFramesOnceAndFailsOverBothWays()
    {
        var pair = CreatePair(TimeSpan.FromMilliseconds(300));
        await using var _a = pair.A;
        await using var _b = pair.B;

        await pair.A.SendTextAsync("first");
        var first = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("first", Assert.IsType<TransportFrame.Text>(first).Value);

        pair.PrimaryA.Blackholed = true;
        pair.PrimaryB.Blackholed = true;

        await pair.A.SendTextAsync("second");
        await pair.A.SendTextAsync("third");

        var second = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(4));
        var third = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal("second", Assert.IsType<TransportFrame.Text>(second).Value);
        Assert.Equal("third", Assert.IsType<TransportFrame.Text>(third).Value);
        Assert.True(pair.A.IsUsingFallback);
        Assert.Equal(TransportKind.Relay, pair.A.Kind);

        // Replay must not deliver the already-delivered "first" again.
        await pair.A.SendTextAsync("fourth");
        var fourth = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal("fourth", Assert.IsType<TransportFrame.Text>(fourth).Value);

        // The opposite direction also fails over when its own acknowledgements never arrive.
        await pair.B.SendTextAsync("reply");
        var reply = await pair.A.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal("reply", Assert.IsType<TransportFrame.Text>(reply).Value);
        Assert.True(pair.B.IsUsingFallback);
    }

    [Fact]
    public async Task PrimaryDisconnectSwitchesToFallbackImmediately()
    {
        var pair = CreatePair(TimeSpan.FromSeconds(10));
        await using var _a = pair.A;
        await using var _b = pair.B;

        await pair.A.SendTextAsync("before");
        var before = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("before", Assert.IsType<TransportFrame.Text>(before).Value);

        pair.PrimaryA.DisconnectBoth();

        await pair.A.SendTextAsync("after");
        var after = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("after", Assert.IsType<TransportFrame.Text>(after).Value);
        Assert.True(pair.A.IsUsingFallback);
    }

    [Fact]
    public async Task CloseCompletesReceiveAndRejectsSends()
    {
        var pair = CreatePair();
        await using var _a = pair.A;
        await using var _b = pair.B;

        await pair.A.SendTextAsync("last");
        var last = await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("last", Assert.IsType<TransportFrame.Text>(last).Value);

        await pair.A.CloseAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pair.A.SendTextAsync("nope"));
        Assert.Null(await pair.B.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2)));
    }
}
