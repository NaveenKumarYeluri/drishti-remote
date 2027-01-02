using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;

namespace DrishtiRemote.Core.Transport;

/// <summary>
/// Session transport that starts on a direct UDP path and transparently fails over to a still-open
/// relay session if the UDP path stops making progress. Every frame is wrapped with a sequence
/// number and acknowledged cumulatively; on failover unacknowledged frames are resent over the
/// relay and duplicate deliveries are dropped, keeping the encrypted session counters aligned.
/// Only enabled when both peers advertise failover support in P2P negotiation.
/// </summary>
internal sealed class FailoverTransport : ITransport, IRekeyableUdpTransport
{
    private const byte FrameText = 1;
    private const byte FrameBinary = 2;
    private const byte FrameAck = 3;
    private const int HeaderSize = 14;
    private const int MaxReorderFrames = 512;
    private const int MaxUnackedFrames = 512;
    private const int MaxInboundFrames = 2048;
    private const long MaxUnackedBytes = 64L * 1024 * 1024;
    private const int AckSendTimeoutMs = 750;
    private static ReadOnlySpan<byte> Magic => "DRF1"u8;

    private readonly ITransport _primary;
    private readonly ITransport _fallback;
    private readonly long _failoverTimeoutMs;
    private readonly Channel<TransportFrame> _inbound = Channel.CreateBounded<TransportFrame>(new BoundedChannelOptions(MaxInboundFrames)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false,
    });

    private readonly object _gate = new();
    private readonly SortedDictionary<ulong, OutgoingFrame> _unacked = new();
    private readonly SortedDictionary<ulong, IncomingFrame> _reorder = new();
    private readonly SemaphoreSlim _sendWake = new(0, int.MaxValue);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly List<CancellationTokenSource> _attemptCtsList = [];

    private CancellationTokenSource _attemptCts;
    private TaskCompletionSource? _spaceSignal;
    private ulong _nextSendSeq;
    private ulong _nextWriteSeq;
    private ulong _lastAckedNext;
    private ulong _nextDeliverSeq;
    private long _unackedBytes;
    private long _unackedSinceMs;
    private long _lastAckProgressMs;
    private int _usingFallbackFlag;
    private bool _fallbackEnded;
    private bool _closed;
    private bool _closing;
    private bool _pendingAck;
    private ulong _pendingAckSeq;
    private bool _pendingAckViaFallback;
    private long _reorderBytes;
    private Task? _sendLoop;
    private Task? _monitorLoop;
    private Task? _primaryReader;
    private Task? _fallbackReader;

    public FailoverTransport(ITransport primary, ITransport fallback, TimeSpan? failoverTimeout = null)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
        var timeout = failoverTimeout ?? TimeSpan.FromSeconds(4);
        _failoverTimeoutMs = (long)Math.Clamp(timeout.TotalMilliseconds, 150, 60000);
        _attemptCts = new CancellationTokenSource();
        lock (_gate)
        {
            _attemptCtsList.Add(_attemptCts);
        }

        _lastAckProgressMs = Environment.TickCount64;
        _primaryReader = Task.Run(() => ReadLoopAsync(_primary, fromFallback: false));
        _fallbackReader = Task.Run(() => ReadLoopAsync(_fallback, fromFallback: true));
        _sendLoop = Task.Run(SendLoopAsync);
        _monitorLoop = Task.Run(MonitorLoopAsync);
    }

    /// <summary>Raised once when the direct UDP path is abandoned in favor of the relay.</summary>
    public event Action? SwitchedToFallback;

    public bool IsUsingFallback => Volatile.Read(ref _usingFallbackFlag) != 0;

    internal ITransport PrimaryTransport => _primary;

    public void RekeySessionToken(byte[] srpSessionKey)
    {
        if (_primary is IRekeyableUdpTransport rekeyable)
        {
            rekeyable.RekeySessionToken(srpSessionKey);
        }
    }

    public TransportKind Kind => IsUsingFallback ? TransportKind.Relay : _primary.Kind;

    public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return SendFrameAsync(FrameText, Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.Length > TcpTransport.MaxFrameBytes - HeaderSize)
        {
            throw new InvalidOperationException($"Frame of {data.Length} bytes exceeds the failover transport limit.");
        }

        return SendFrameAsync(FrameBinary, data, cancellationToken);
    }

    private async Task SendFrameAsync(byte type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length > TcpTransport.MaxFrameBytes - HeaderSize)
        {
            throw new InvalidOperationException($"Frame of {payload.Length} bytes exceeds the failover transport limit.");
        }

        await WaitForSpaceAsync(cancellationToken).ConfigureAwait(false);
        OutgoingFrame frame;
        lock (_gate)
        {
            if (_closed || _closing)
            {
                throw new ObjectDisposedException(nameof(FailoverTransport));
            }

            var seq = _nextSendSeq++;
            frame = new OutgoingFrame(seq, BuildFrame(type, seq, payload.Span), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _unacked[seq] = frame;
            _unackedBytes += payload.Length;
            if (_unacked.Count == 1)
            {
                _unackedSinceMs = Environment.TickCount64;
            }
        }

        SignalSend();
        await frame.Written.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForSpaceAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task waitTask;
            lock (_gate)
            {
                if (_closed || _closing)
                {
                    throw new ObjectDisposedException(nameof(FailoverTransport));
                }

                if (_unacked.Count < MaxUnackedFrames && _unackedBytes < MaxUnackedBytes)
                {
                    return;
                }

                _spaceSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _spaceSignal.Task;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<TransportFrame?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_inbound.Reader.TryRead(out var frame))
                {
                    return frame;
                }
            }

            return null;
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public Task CloseAsync() => CloseCoreAsync(dispose: false);

    public async ValueTask DisposeAsync()
    {
        await CloseCoreAsync(dispose: true).ConfigureAwait(false);
    }

    private async Task CloseCoreAsync(bool dispose)
    {
        CancellationTokenSource attempt;
        var first = false;
        lock (_gate)
        {
            if (!_closed)
            {
                _closed = true;
                first = true;
            }

            _closing = true;
            attempt = _attemptCts;
        }

        if (first)
        {
            try
            {
                attempt.Cancel();
            }
            catch
            {
                // ignored
            }

            try
            {
                _lifetimeCts.Cancel();
            }
            catch
            {
                // ignored
            }

            FailPending(new ObjectDisposedException(nameof(FailoverTransport)));
            _inbound.Writer.TryComplete();
            SignalSend();

            try
            {
                await _primary.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }

            try
            {
                await _fallback.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        }

        var loops = new[] { _sendLoop, _monitorLoop, _primaryReader, _fallbackReader };
        try
        {
            await Task.WhenAll(loops.Select(t => t ?? Task.CompletedTask)).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // ignored
        }

        if (dispose)
        {
            try
            {
                await _primary.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }

            try
            {
                await _fallback.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }

            lock (_gate)
            {
                foreach (var cts in _attemptCtsList)
                {
                    cts.Dispose();
                }

                _attemptCtsList.Clear();
                _spaceSignal?.TrySetResult();
                _spaceSignal = null;
            }

            _sendWake.Dispose();
            _lifetimeCts.Dispose();
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            while (!_lifetimeCts.IsCancellationRequested)
            {
                OutgoingFrame? frame = null;
                var useFallback = false;
                var sendAck = false;
                ulong ackNext = 0;
                var ackViaFallback = false;
                CancellationToken attemptToken;
                lock (_gate)
                {
                    if (_closed)
                    {
                        break;
                    }

                    if (_pendingAck)
                    {
                        _pendingAck = false;
                        sendAck = true;
                        ackNext = _pendingAckSeq;
                        ackViaFallback = _pendingAckViaFallback || _usingFallbackFlag != 0;
                    }

                    if (_nextWriteSeq < _lastAckedNext)
                    {
                        _nextWriteSeq = _lastAckedNext;
                    }

                    while (_nextWriteSeq < _nextSendSeq && !_unacked.ContainsKey(_nextWriteSeq))
                    {
                        _nextWriteSeq++;
                    }

                    if (_nextWriteSeq < _nextSendSeq && _unacked.TryGetValue(_nextWriteSeq, out var candidate))
                    {
                        frame = candidate;
                        useFallback = _usingFallbackFlag != 0;
                    }

                    attemptToken = _attemptCts.Token;
                }

                if (sendAck)
                {
                    await SendAckBestEffortAsync(ackNext, ackViaFallback).ConfigureAwait(false);
                }

                if (frame is null)
                {
                    try
                    {
                        await _sendWake.WaitAsync(100, _lifetimeCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                try
                {
                    if (useFallback)
                    {
                        await _fallback.SendBinaryAsync(frame.Wire, attemptToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _primary.SendBinaryAsync(frame.Wire, attemptToken).ConfigureAwait(false);
                    }

                    var accepted = false;
                    lock (_gate)
                    {
                        if (useFallback || !IsUsingFallback)
                        {
                            frame.Written.TrySetResult();
                            if (_nextWriteSeq == frame.Seq)
                            {
                                _nextWriteSeq++;
                            }

                            accepted = true;
                        }
                    }

                    if (!accepted)
                    {
                        // Path switched while the send was in flight; resend from the cumulative ACK.
                        SignalSend();
                    }
                }
                catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Retry on the new route selected by SwitchToFallback.
                    continue;
                }
                catch (Exception ex)
                {
                    if (!useFallback)
                    {
                        SwitchToFallback();
                        continue;
                    }

                    FailSession(ex);
                    break;
                }
            }
        }
        catch
        {
            FailSession(null);
        }
    }

    private async Task MonitorLoopAsync()
    {
        try
        {
            while (!_lifetimeCts.IsCancellationRequested)
            {
                await Task.Delay(100, _lifetimeCts.Token).ConfigureAwait(false);
                var switchNow = false;
                lock (_gate)
                {
                    if (_usingFallbackFlag == 0 && !_closed && !_closing && _unacked.Count > 0)
                    {
                        var now = Environment.TickCount64;
                        var lastProgress = Math.Max(_unackedSinceMs, _lastAckProgressMs);
                        switchNow = now - lastProgress >= _failoverTimeoutMs;
                    }
                }

                if (switchNow)
                {
                    SwitchToFallback();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
        catch
        {
            // ignored
        }
    }

    private async Task ReadLoopAsync(ITransport source, bool fromFallback)
    {
        try
        {
            while (!_lifetimeCts.IsCancellationRequested)
            {
                var frame = await source.ReceiveAsync(_lifetimeCts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                HandleIncomingFrame(frame, fromFallback);
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
        catch
        {
            // treated as path failure below
        }

        var failNow = false;
        var switchNow = false;
        lock (_gate)
        {
            if (fromFallback)
            {
                _fallbackEnded = true;
                if (!_closed && !_closing && _usingFallbackFlag != 0)
                {
                    failNow = true;
                }
            }
            else
            {
                if (!_closed && !_closing && _usingFallbackFlag == 0)
                {
                    if (_fallbackEnded)
                    {
                        failNow = true;
                    }
                    else
                    {
                        // A graceful UDP `bye` can mean the peer switched to relay, so keep the
                        // session alive via the fallback instead of treating it as a full close.
                        switchNow = true;
                    }
                }
            }
        }

        if (failNow)
        {
            FailSession(new IOException("The session transport was closed by the peer."));
        }
        else if (switchNow)
        {
            SwitchToFallback();
        }
    }

    private bool _closingLocked()
    {
        lock (_gate)
        {
            return _closed || _closing;
        }
    }

    private void HandleIncomingFrame(TransportFrame frame, bool fromFallback)
    {
        if (!TryParseFrame(frame, out var type, out var seq, out var payload))
        {
            return;
        }

        if (type == FrameAck)
        {
            if (payload is null || payload.Length != 0)
            {
                return;
            }

            ProcessAck(seq);
            return;
        }

        if (payload is null)
        {
            return;
        }

        var shouldWakeAck = false;
        var overflowed = false;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            if (seq < _nextDeliverSeq)
            {
                // Duplicate delivery (e.g. resent over the relay after failover): re-ack current state.
                shouldWakeAck = QueueAckLocked(_nextDeliverSeq, fromFallback);
            }
            else if (seq == _nextDeliverSeq)
            {
                if (!DeliverLocked(type, payload))
                {
                    overflowed = true;
                }
                else
                {
                    _nextDeliverSeq++;
                    while (_reorder.TryGetValue(_nextDeliverSeq, out var next))
                    {
                        _reorder.Remove(_nextDeliverSeq);
                        _reorderBytes -= next.Payload.Length;
                        if (!DeliverLocked(next.Type, next.Payload))
                        {
                            overflowed = true;
                            break;
                        }

                        _nextDeliverSeq++;
                    }

                    if (!overflowed)
                    {
                        shouldWakeAck = QueueAckLocked(_nextDeliverSeq, fromFallback);
                    }
                }
            }
            else
            {
                var ahead = seq - _nextDeliverSeq;
                if (ahead <= MaxReorderFrames &&
                    _reorder.Count < MaxReorderFrames &&
                    _reorderBytes + payload.Length <= MaxUnackedBytes &&
                    !_reorder.ContainsKey(seq))
                {
                    _reorder[seq] = new IncomingFrame(type, payload);
                    _reorderBytes += payload.Length;
                }
            }
        }

        if (overflowed)
        {
            FailSession(new IOException("Inbound frame queue overflowed."));
            return;
        }

        if (shouldWakeAck)
        {
            SignalSend();
        }
    }

    private bool QueueAckLocked(ulong ackSeq, bool viaFallback)
    {
        var wasPending = _pendingAck;
        _pendingAck = true;
        _pendingAckSeq = ackSeq;
        _pendingAckViaFallback = viaFallback || _usingFallbackFlag != 0;
        return !wasPending;
    }

    private bool DeliverLocked(byte type, byte[] payload)
    {
        if (type == FrameText)
        {
            return _inbound.Writer.TryWrite(new TransportFrame.Text(Encoding.UTF8.GetString(payload)));
        }

        if (type == FrameBinary)
        {
            return _inbound.Writer.TryWrite(new TransportFrame.Binary(payload));
        }

        return true;
    }

    private void ProcessAck(ulong ackNext)
    {
        TaskCompletionSource? spaceSignal = null;
        lock (_gate)
        {
            if (ackNext > _nextSendSeq)
            {
                ackNext = _nextSendSeq;
            }

            if (ackNext <= _lastAckedNext)
            {
                return;
            }

            _lastAckedNext = ackNext;
            var toRemove = new List<ulong>();
            foreach (var (seq, frame) in _unacked)
            {
                if (seq >= ackNext)
                {
                    break;
                }

                toRemove.Add(seq);
                _unackedBytes -= frame.PayloadLength;
            }

            foreach (var seq in toRemove)
            {
                _unacked.Remove(seq);
            }

            if (_unackedBytes < 0)
            {
                _unackedBytes = 0;
            }

            _lastAckProgressMs = Environment.TickCount64;
            if (_unacked.Count == 0)
            {
                _unackedSinceMs = 0;
            }

            spaceSignal = _spaceSignal;
            _spaceSignal = null;
        }

        spaceSignal?.TrySetResult();
        SignalSend();
    }

    private async Task SendAckBestEffortAsync(ulong ackNext, bool viaFallback)
    {
        if (_closingLocked())
        {
            return;
        }

        var wire = BuildFrame(FrameAck, ackNext, ReadOnlySpan<byte>.Empty);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            cts.CancelAfter(AckSendTimeoutMs);
            if (viaFallback)
            {
                await _fallback.SendBinaryAsync(wire, cts.Token).ConfigureAwait(false);
            }
            else
            {
                await _primary.SendBinaryAsync(wire, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // ACK loss is recovered by failover replay and the peer's cumulative ACKs.
        }
    }

    private void SwitchToFallback()
    {
        CancellationTokenSource? oldAttempt = null;
        var switched = false;
        var failNow = false;
        lock (_gate)
        {
            if (_usingFallbackFlag != 0 || _closed || _closing)
            {
                return;
            }

            if (_fallbackEnded)
            {
                failNow = true;
            }
            else
            {
                Volatile.Write(ref _usingFallbackFlag, 1);
                _nextWriteSeq = Math.Min(_lastAckedNext, _nextSendSeq);
                oldAttempt = _attemptCts;
                _attemptCts = new CancellationTokenSource();
                _attemptCtsList.Add(_attemptCts);
                switched = true;
            }
        }

        if (failNow)
        {
            FailSession(new IOException("The relay connection is no longer available."));
            return;
        }

        if (!switched)
        {
            return;
        }

        try
        {
            oldAttempt?.Cancel();
        }
        catch
        {
            // ignored
        }

        SignalSend();
        _ = Task.Run(async () =>
        {
            try
            {
                if (_primary is UdpTransport udp)
                {
                    udp.Abort();
                }
                else
                {
                    await _primary.CloseAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // ignored
            }
        });
        try
        {
            SwitchedToFallback?.Invoke();
        }
        catch
        {
            // callback failures must not disrupt the transport
        }
    }

    private void FailSession(Exception? error)
    {
        var first = false;
        lock (_gate)
        {
            if (!_closed)
            {
                _closed = true;
                first = true;
            }

            _closing = true;
        }

        if (!first)
        {
            return;
        }

        try
        {
            _lifetimeCts.Cancel();
        }
        catch
        {
            // ignored
        }

        FailPending(error ?? new IOException("The session transport closed."));
        _inbound.Writer.TryComplete();
        SignalSend();
        _ = Task.Run(async () =>
        {
            try
            {
                await _primary.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }

            try
            {
                await _fallback.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // ignored
            }
        });
    }

    private void FailPending(Exception error)
    {
        List<OutgoingFrame> frames;
        lock (_gate)
        {
            frames = [.. _unacked.Values];
        }

        foreach (var frame in frames)
        {
            frame.Written.TrySetException(error);
        }
    }

    private void SignalSend()
    {
        try
        {
            _sendWake.Release();
        }
        catch (ObjectDisposedException)
        {
            // Shutdown raced the signal.
        }
        catch (SemaphoreFullException)
        {
            // Already signaled.
        }
    }

    private static byte[] BuildFrame(byte type, ulong seq, ReadOnlySpan<byte> payload)
    {
        var bytes = new byte[HeaderSize + payload.Length];
        Magic.CopyTo(bytes);
        bytes[4] = type;
        bytes[5] = 0;
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(6, 8), seq);
        payload.CopyTo(bytes.AsSpan(HeaderSize));
        return bytes;
    }

    private static bool TryParseFrame(TransportFrame frame, out byte type, out ulong seq, out byte[]? payload)
    {
        type = 0;
        seq = 0;
        payload = null;
        if (frame is not TransportFrame.Binary binary || binary.Data.Length < HeaderSize ||
            !binary.Data.AsSpan(0, 4).SequenceEqual(Magic))
        {
            return false;
        }

        type = binary.Data[4];
        if (type is not (FrameText or FrameBinary or FrameAck) || binary.Data[5] != 0)
        {
            return false;
        }

        seq = BinaryPrimitives.ReadUInt64BigEndian(binary.Data.AsSpan(6, 8));
        payload = binary.Data.AsSpan(HeaderSize).ToArray();
        return true;
    }

    private sealed record OutgoingFrame(ulong Seq, byte[] Wire, TaskCompletionSource Written)
    {
        public int PayloadLength => Wire.Length - HeaderSize;
    }

    private sealed record IncomingFrame(byte Type, byte[] Payload);
}
