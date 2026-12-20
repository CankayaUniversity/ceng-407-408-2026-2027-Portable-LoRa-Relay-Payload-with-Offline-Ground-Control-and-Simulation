using Gcs.Core.Serial;
using RelaySim.Protocol;

namespace NodeEmulator;

/// <summary>
/// Makes the emulated GPS follow the simulation: listens on its own UDP port, pings the
/// simulation once a second (a ping makes the simulation send it sim_state too, next to the GCS)
/// and moves Node A, Node B and the relay to the vehicles and the UAV of each sim_state.
/// Without the simulation the nodes keep their last position.
/// </summary>
public sealed class SimPositionFeed : IDisposable
{
    public const int DefaultLocalPort = 47003;

    /// <summary>No sim_state for this long: the simulation is paused or closed.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(3);

    private readonly EmulatedNodeA _node;
    private readonly UdpLink _udp;
    private readonly CancellationTokenSource _cts = new();
    private long _lastStateTicks;
    private bool _following;
    private Task? _pingLoop;

    public SimPositionFeed(EmulatedNodeA node, int localPort = DefaultLocalPort, string simHost = "127.0.0.1", int simPort = 47001)
    {
        _node = node;
        _udp = new UdpLink(localPort, simHost, simPort);
        _udp.MessageReceived += (m, _) => { if (m is SimState s) Apply(s); };
        Description = $"UDP {localPort} → {simHost}:{simPort}";
    }

    public string Description { get; }
    public long StatesReceived { get; private set; }

    /// <summary>One line when following starts or stops.</summary>
    public event Action<string>? Log;

    public void Start()
    {
        _udp.Start();
        _pingLoop ??= Task.Run(PingLoop);
    }

    private async Task PingLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        long id = 0;
        do
        {
            _udp.Send(new Ping { Id = ++id });
            long last = Interlocked.Read(ref _lastStateTicks);
            if (_following && last != 0 && DateTime.UtcNow.Ticks - last > StaleAfter.Ticks)
            {
                _following = false;
                Log?.Invoke("simulation silent (paused or closed): positions stay where they are");
            }
        }
        while (await timer.WaitForNextTickAsync(_cts.Token).AsTask().ContinueWith(t => !t.IsCanceled && t.Result));
    }

    /// <summary>Applies one sim_state (also called directly by tests).</summary>
    public void Apply(SimState s)
    {
        StatesReceived++;
        Interlocked.Exchange(ref _lastStateTicks, DateTime.UtcNow.Ticks);
        Move(NodeId.NodeA, s.NodeA?.Position);
        Move(NodeId.NodeB, s.NodeB?.Position);
        Move(NodeId.Relay, s.Position);
        if (!_following)
        {
            _following = true;
            Log?.Invoke("following the simulation: GPS of A, B and the relay = vehicles and UAV in the simulation");
        }
    }

    private void Move(byte node, Position? p)
    {
        // The simulation's own lat/lon: right for any scene, not only the campus origin.
        if (p is { E: { } e, N: { } n, U: { } u } && double.IsFinite(e) && double.IsFinite(n) && double.IsFinite(u))
            _node.SetPosition(node, e, n, u, $"simulation ({Description})", p.Lat, p.Lon);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp.Dispose();
        try { _pingLoop?.Wait(500); } catch { /* shutting down */ }
    }
}
