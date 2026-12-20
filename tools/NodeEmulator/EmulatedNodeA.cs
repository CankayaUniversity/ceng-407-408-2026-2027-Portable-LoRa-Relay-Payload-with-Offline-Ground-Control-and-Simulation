using System.Net;
using System.Net.Sockets;
using System.Text;
using Gcs.Core.Serial;

namespace NodeEmulator;

/// <summary>
/// Stands in for Node A until the boards are ready. Listens on TCP and speaks the serial frame
/// protocol (docs/serial-protocol.md) to one GCS at a time:
/// telemetry for A, B and the relay plus a link table every interval, TX_STATUS and a reply from
/// Node B for every text message, alerts on low battery and link loss.
/// </summary>
public sealed class EmulatedNodeA : IAsyncDisposable
{
    // Scene origin of the campus scenes (RelaySim GeoReference) and its altitude MSL: the ENU
    // "up" of a node is relative to it, as in the simulation.
    private const double OriginLat = 39.8193731, OriginLon = 32.5633509, OriginMsl = 1006.6;
    private const double EarthRadius = 6378137.0;
    private const byte BufferCapacity = 32;

    private readonly TcpListener _listener;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _replyDelay;
    private readonly Random _rng;
    private readonly object _gate = new();
    private readonly Dictionary<byte, SimNode> _nodes;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Task? _acceptLoop;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private RadioConfig _config = new();
    private ushort _nextMessageIdFromB = 1;

    public EmulatedNodeA(int port = 47100, TimeSpan? telemetryInterval = null, TimeSpan? replyDelay = null, int seed = 1)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _interval = telemetryInterval ?? TimeSpan.FromSeconds(5);
        _replyDelay = replyDelay ?? TimeSpan.FromSeconds(1);
        _rng = new Random(seed);
        _nodes = new Dictionary<byte, SimNode>
        {
            [NodeId.NodeA] = new(NodeId.NodeA, -310, 10, 1.5, 8100, 0.4),
            [NodeId.NodeB] = new(NodeId.NodeB, 250, 25, 1.5, 7900, 0.4),
            [NodeId.Relay] = new(NodeId.Relay, -40, -70, 71.2, 7600, 1.0),
        };
    }

    /// <summary>The port actually listened on (useful when 0 was passed).</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public bool DirectLinkUp { get; private set; } = true;
    public bool ClientConnected => _client is not null;
    public RadioConfig Config { get { lock (_gate) return _config; } }

    /// <summary>Where the node positions come from ("fixed", or the simulation).</summary>
    public string PositionSource { get; private set; } = "fixed";

    /// <summary>
    /// Moves a node (ENU metres, up relative to the scene origin altitude). Its next telemetry
    /// reports the new GPS fix. Used to follow the vehicles and the UAV of the simulation.
    /// </summary>
    /// <param name="lat">GPS latitude to report; null = computed from east/north with the campus origin.</param>
    public void SetPosition(byte node, double east, double north, double up, string source, double? lat = null, double? lon = null)
    {
        lock (_gate)
        {
            var n = _nodes[node];
            n.East = east; n.North = north; n.Up = up;
            n.Lat = lat; n.Lon = lon;
            PositionSource = source;
        }
    }

    public (double East, double North, double Up) PositionOf(byte node)
    {
        lock (_gate)
        {
            var n = _nodes[node];
            return (n.East, n.North, n.Up);
        }
    }

    /// <summary>One line per event, for the console.</summary>
    public event Action<string>? Log;

    public void Start()
    {
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoop(_cts.Token));
    }

    public async Task DropDirectLinkAsync()
    {
        if (!DirectLinkUp) return;
        DirectLinkUp = false;
        Log?.Invoke("A–B link dropped; messages to B now go through the relay");
        await SendAsync(new Alert(NodeId.NodeA, AlertCode.LinkLost, NodeId.NodeB));
    }

    public async Task RestoreDirectLinkAsync()
    {
        if (DirectLinkUp) return;
        DirectLinkUp = true;
        Log?.Invoke("A–B link restored");
        await SendAsync(new Alert(NodeId.NodeA, AlertCode.LinkRestored, NodeId.NodeB));
    }

    /// <summary>Drops a node's battery just below the low-battery threshold and sends the alert at once.</summary>
    public async Task DrainBatteryAsync(byte node)
    {
        ushort mv;
        lock (_gate)
        {
            var n = _nodes[node];
            n.BatteryMv = _config.LowBatteryMv - 100;
            n.LowAlertSent = true;
            mv = (ushort)n.BatteryMv;
        }
        Log?.Invoke($"{NodeId.Name(node)} battery drained to {mv / 1000.0:F2} V");
        await SendAsync(new Alert(node, AlertCode.LowBattery, (short)mv));
    }

    public void ChargeBattery(byte node)
    {
        lock (_gate)
        {
            _nodes[node].BatteryMv = 8400;
            _nodes[node].LowAlertSent = false;
        }
        Log?.Invoke($"{NodeId.Name(node)} battery charged to 8.40 V");
    }

    /// <summary>Closes the current GCS connection, as if the USB cable was pulled. New connections are still accepted.</summary>
    public void CloseClient()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is null) return;
        client.Dispose();
        Log?.Invoke("GCS connection closed");
    }

    public string Status()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"listening on 127.0.0.1:{Port}, GCS {(ClientConnected ? "connected" : "not connected")}");
        sb.AppendLine($"A–B link {(DirectLinkUp ? "up" : "DOWN (via relay)")}, SF{_config.SpreadingFactor}, {_config.TxPowerDbm} dBm");
        lock (_gate)
        {
            sb.AppendLine($"positions: {PositionSource}");
            foreach (var n in _nodes.Values)
                sb.AppendLine($"  {NodeId.Name(n.Id),-7} battery {n.BatteryMv / 1000.0:F2} V ({SocPct(n.BatteryMv)} %), buffer {n.Buffer}/{BufferCapacity}, " +
                              $"ENU ({n.East:F0}, {n.North:F0}, {n.Up:F0}) m");
        }
        return sb.ToString().TrimEnd();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        CloseClient();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop; } catch { /* stopping */ }
        }
        _cts.Dispose();
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }

            client.NoDelay = true;
            CloseClient();   // one GCS at a time
            _client = client;
            _stream = client.GetStream();
            Log?.Invoke($"GCS connected from {client.Client.RemoteEndPoint}");

            using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var telemetry = Task.Run(() => TelemetryLoop(clientCts.Token));
            await ReadLoop(client, clientCts.Token);
            clientCts.Cancel();
            try { await telemetry; } catch (OperationCanceledException) { }
            if (ReferenceEquals(_client, client)) CloseClient();
        }
    }

    private async Task ReadLoop(TcpClient client, CancellationToken ct)
    {
        var parser = new FrameParser();
        var buffer = new byte[1024];
        try
        {
            var stream = client.GetStream();
            while (!ct.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(buffer, ct);
                if (n == 0) break;
                foreach (var frame in parser.Push(buffer.AsSpan(0, n)))
                {
                    if (NodeMessageCodec.TryDecode(frame, out var message, out var error))
                        _ = Task.Run(() => HandleAsync(message!, ct), ct);
                    else
                        Log?.Invoke($"bad frame from GCS: {error}");
                }
            }
        }
        catch (Exception)
        {
            // Closed by the GCS, by CloseClient or by shutdown: all end this connection.
        }
        Log?.Invoke("GCS disconnected");
    }

    private async Task HandleAsync(NodeMessage message, CancellationToken ct)
    {
        try
        {
            switch (message)
            {
                case TxRequest tx: await HandleTextAsync(tx, ct); break;
                case ConfigRequest:
                    await SendAsync(Config, ct);
                    break;
                case RadioConfig cfg:
                    lock (_gate) _config = cfg;
                    Log?.Invoke($"config applied: {cfg.FrequencyKhz / 1000.0:F1} MHz, SF{cfg.SpreadingFactor}, {cfg.TxPowerDbm} dBm, low battery {cfg.LowBatteryMv} mV");
                    await SendAsync(cfg, ct);
                    break;
                default:
                    Log?.Invoke($"ignored {message.Type} from GCS");
                    break;
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HandleTextAsync(TxRequest tx, CancellationToken ct)
    {
        Log?.Invoke($"GCS → {NodeId.Name(tx.Destination)} #{tx.MessageId}: {tx.Text}");
        bool toB = tx.Destination == NodeId.NodeB;
        bool viaRelay = toB && !DirectLinkUp;
        await SendAsync(new TxStatus(tx.MessageId, viaRelay ? TxState.SentViaRelay : TxState.SentDirect, 0), ct);

        if (tx.AckRequired)
        {
            await Task.Delay(_replyDelay / 2, ct);
            await SendAsync(new TxStatus(tx.MessageId, TxState.Acked, 0), ct);
        }
        if (!toB) return;

        await Task.Delay(_replyDelay, ct);
        var (rssi, snr) = viaRelay ? LinkQuality(NodeId.NodeA, NodeId.Relay) : LinkQuality(NodeId.NodeA, NodeId.NodeB);
        string text = $"alındı #{tx.MessageId}: {tx.Text}";
        if (Encoding.UTF8.GetByteCount(text) > TxRequest.MaxTextBytes) text = $"alındı #{tx.MessageId}";
        ushort id;
        lock (_gate) id = _nextMessageIdFromB++;
        await SendAsync(new RxIndication(NodeId.NodeB, NodeId.NodeA, id, rssi, snr, viaRelay, text), ct);
    }

    private async Task TelemetryLoop(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_interval);
        do
        {
            var messages = new List<NodeMessage>();
            lock (_gate)
            {
                foreach (var n in _nodes.Values)
                {
                    n.Sequence++;
                    n.BatteryMv = System.Math.Max(6000, n.BatteryMv - n.DrainMvPerTick);
                    n.Buffer = (byte)(n.Id == NodeId.Relay && !DirectLinkUp ? _rng.Next(1, 6) : 0);
                    messages.Add(TelemetryFor(n));
                    if (!n.LowAlertSent && n.BatteryMv < _config.LowBatteryMv)
                    {
                        n.LowAlertSent = true;
                        messages.Add(new Alert(n.Id, AlertCode.LowBattery, (short)n.BatteryMv));
                    }
                }
                messages.Add(LinkTableNow());
            }
            foreach (var m in messages) await SendAsync(m, ct);
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    private Telemetry TelemetryFor(SimNode n)
    {
        // RSSI/SNR of the last packet this node heard.
        var (rssi, snr) = n.Id switch
        {
            NodeId.Relay => LinkQuality(NodeId.NodeA, NodeId.Relay),
            _ when DirectLinkUp => LinkQuality(NodeId.NodeA, NodeId.NodeB),
            NodeId.NodeA => LinkQuality(NodeId.NodeA, NodeId.Relay),
            _ => LinkQuality(NodeId.Relay, NodeId.NodeB),
        };
        double lat = n.Lat ?? OriginLat + n.North / EarthRadius * 180 / System.Math.PI;
        double lon = n.Lon ?? OriginLon + n.East / (EarthRadius * System.Math.Cos(OriginLat * System.Math.PI / 180)) * 180 / System.Math.PI;
        return new Telemetry(
            n.Id, n.Sequence, (uint)(Environment.TickCount64 / 1000 - n.StartS), (ushort)n.BatteryMv, SocPct(n.BatteryMv),
            n.Buffer, BufferCapacity, (ushort)(n.Id == NodeId.Relay ? 8 : 3), rssi, snr,
            System.Math.Round(lat, 7), System.Math.Round(lon, 7), OriginMsl + n.Up, true, 0, 0);
    }

    private LinkTable LinkTableNow()
    {
        LinkEntry Entry(byte from, byte to, bool up)
        {
            var (rssi, snr) = LinkQuality(from, to);
            byte pdr = up ? (byte)_rng.Next(95, 101) : (byte)0;
            var state = !up ? LinkState.Down : snr < -5 ? LinkState.Weak : LinkState.Ok;
            return new LinkEntry(from, to, rssi, snr, pdr, state);
        }
        return new LinkTable([
            Entry(NodeId.NodeA, NodeId.NodeB, DirectLinkUp),
            Entry(NodeId.NodeA, NodeId.Relay, true),
            Entry(NodeId.Relay, NodeId.NodeB, true),
        ]);
    }

    /// <summary>Typical SF9 values from the campus simulation, with a little noise.</summary>
    private (double Rssi, double Snr) LinkQuality(byte from, byte to)
    {
        (double rssi, double snr) = (from, to) switch
        {
            (NodeId.NodeA, NodeId.NodeB) when DirectLinkUp => (-108, 1.5),
            (NodeId.NodeA, NodeId.NodeB) => (-131, -14),
            (NodeId.NodeA, NodeId.Relay) => (-88, 7.5),
            _ => (-95, 4),
        };
        lock (_gate)   // Random is not thread-safe
            return (System.Math.Round(rssi + _rng.NextDouble() * 4 - 2, 1), System.Math.Round(snr + _rng.NextDouble() * 2 - 1, 1));
    }

    /// <summary>2S Li-ion: 6.0 V empty, 8.4 V full, linear in between (good enough for the emulator).</summary>
    private static byte SocPct(double mv) => (byte)System.Math.Clamp(System.Math.Round((mv - 6000) / 24), 0, 100);

    private async Task SendAsync(NodeMessage message, CancellationToken ct = default)
    {
        var stream = _stream;
        if (stream is null || _client is null) return;
        var bytes = message.ToFrameBytes();
        await _writeLock.WaitAsync(ct);
        try { await stream.WriteAsync(bytes, ct); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally { _writeLock.Release(); }
    }

    private sealed class SimNode(byte id, double east, double north, double up, double batteryMv, double drainMvPerTick)
    {
        public byte Id { get; } = id;
        public double East { get; set; } = east;
        public double North { get; set; } = north;
        public double Up { get; set; } = up;
        public double? Lat { get; set; }
        public double? Lon { get; set; }
        public double DrainMvPerTick { get; } = drainMvPerTick;
        public double BatteryMv { get; set; } = batteryMv;
        public bool LowAlertSent { get; set; }
        public ushort Sequence { get; set; }
        public byte Buffer { get; set; }
        public long StartS { get; } = Environment.TickCount64 / 1000;
    }
}
