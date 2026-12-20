using Gcs.Core.Serial;

namespace Gcs.Core.Link;

/// <summary>
/// Connection to Node A. One background loop reads the transport, feeds the
/// <see cref="FrameParser"/> and raises <see cref="MessageReceived"/> per decoded message, so the
/// window never waits on the port. Events are raised on that background thread; a WPF window
/// must hand them to its dispatcher. A link is used for one connection: after
/// <see cref="Disconnected"/> create a new one to reconnect.
/// </summary>
public sealed class NodeLink : IAsyncDisposable
{
    private readonly ITransport _transport;
    private readonly FrameParser _parser = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _readLoop;
    private Timer? _watchdog;
    private int _disconnected;
    private bool _silent;
    private long _framesReceived, _framesSent, _decodeErrors;
    private DateTime _connectedUtc;
    private long _lastFrameTicks;

    public NodeLink(ITransport transport, TimeSpan? silenceTimeout = null)
    {
        _transport = transport;
        SilenceTimeout = silenceTimeout ?? TimeSpan.FromSeconds(15);
    }

    public string Description => _transport.Description;

    /// <summary>No frame for this long raises <see cref="SilenceChanged"/>(true). Telemetry comes every 5 s.</summary>
    public TimeSpan SilenceTimeout { get; }

    public bool IsConnected { get; private set; }
    public bool IsSilent => _silent;

    public event Action<NodeMessage>? MessageReceived;
    /// <summary>A frame passed the CRC but its payload did not match its type.</summary>
    public event Action<string>? DecodeError;
    /// <summary>Raised once when the connection ends; the argument says why.</summary>
    public event Action<string>? Disconnected;
    public event Action<bool>? SilenceChanged;

    public LinkCounters Counters
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastFrameTicks);
            return new LinkCounters(
                Interlocked.Read(ref _framesReceived),
                Interlocked.Read(ref _framesSent),
                _parser.CrcErrors,
                _parser.BytesSkipped,
                _parser.BytesOverflowed,
                Interlocked.Read(ref _decodeErrors),
                ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc));
        }
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (IsConnected || _readLoop is not null) throw new InvalidOperationException("Already connected.");
        await _transport.OpenAsync(ct);
        IsConnected = true;
        _connectedUtc = DateTime.UtcNow;
        _cts = new CancellationTokenSource();
        _readLoop = Task.Run(() => ReadLoop(_cts.Token));
        var period = TimeSpan.FromMilliseconds(System.Math.Clamp(SilenceTimeout.TotalMilliseconds / 4, 50, 1000));
        _watchdog = new Timer(_ => CheckSilence(), null, period, period);
    }

    public async Task SendAsync(NodeMessage message, CancellationToken ct = default)
    {
        if (!IsConnected) throw new InvalidOperationException("Not connected.");
        var bytes = message.ToFrameBytes();
        await _writeLock.WaitAsync(ct);
        try
        {
            await _transport.WriteAsync(bytes, ct);
            Interlocked.Increment(ref _framesSent);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        if (_cts is null) return;
        MarkDisconnected("disconnected by the operator");
        _cts.Cancel();
        await _transport.DisposeAsync();   // ends a serial read that ignores the token
        if (_readLoop is not null)
        {
            try { await _readLoop; } catch { /* reason already reported */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _cts?.Dispose();
        _writeLock.Dispose();
    }

    private async Task ReadLoop(CancellationToken ct)
    {
        var buffer = new byte[1024];
        string reason = "connection closed by Node A";
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await _transport.ReadAsync(buffer, ct);
                if (n == 0) break;
                foreach (var frame in _parser.Push(buffer.AsSpan(0, n)))
                    Handle(frame);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            reason = "disconnected by the operator";
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }
        MarkDisconnected(reason);
    }

    private void Handle(Frame frame)
    {
        Interlocked.Increment(ref _framesReceived);
        Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
        if (NodeMessageCodec.TryDecode(frame, out var message, out var error))
        {
            MessageReceived?.Invoke(message!);
        }
        else
        {
            Interlocked.Increment(ref _decodeErrors);
            DecodeError?.Invoke(error!);
        }
    }

    private void CheckSilence()
    {
        if (!IsConnected) return;
        long ticks = Interlocked.Read(ref _lastFrameTicks);
        var last = ticks == 0 ? _connectedUtc : new DateTime(ticks, DateTimeKind.Utc);
        bool silent = DateTime.UtcNow - last > SilenceTimeout;
        if (silent == _silent) return;
        _silent = silent;
        SilenceChanged?.Invoke(silent);
    }

    private void MarkDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) != 0) return;
        IsConnected = false;
        _watchdog?.Dispose();
        Disconnected?.Invoke(reason);
    }
}

public sealed record LinkCounters(
    long FramesReceived,
    long FramesSent,
    long CrcErrors,
    long BytesSkipped,
    long BytesOverflowed,
    long DecodeErrors,
    DateTime? LastFrameUtc);
