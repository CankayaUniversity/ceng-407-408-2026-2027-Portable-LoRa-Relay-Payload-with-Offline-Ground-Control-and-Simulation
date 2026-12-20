using RelaySim.Core.Math;
using RelaySim.Core.Rf;
using RelaySim.Protocol;

namespace Gcs.Core.Mission;

/// <summary>
/// UDP link to the 6-DOF simulation (FR8, docs/udp-protocol.md): the GCS listens on
/// <c>gcsPort</c> (47002) and sends to the simulation's <c>listenPort</c> (47001).
/// Events are raised on the receive thread.
/// </summary>
public sealed class SimLink : IDisposable
{
    /// <summary>The simulation sends sim_state at ~20 Hz; quieter than this counts as not running.</summary>
    public static readonly TimeSpan AliveTimeout = TimeSpan.FromSeconds(2);

    private readonly UdpLink _udp;
    private long _seq;
    private SimState? _state;
    private ChannelTableMessage? _table;
    private long _stateTicks, _tableTicks, _pongTicks;
    private long _rttMicros = -1;

    public SimLink(int listenPort = 47002, string simHost = "127.0.0.1", int simPort = 47001)
    {
        _udp = new UdpLink(listenPort, simHost, simPort);
        _udp.MessageReceived += (m, _) => OnMessage(m);
        Description = $"UDP {listenPort} ⇄ {simHost}:{simPort}";
    }

    public string Description { get; }

    public SimState? LastState => Volatile.Read(ref _state);
    public ChannelTableMessage? LastTable => Volatile.Read(ref _table);
    public DateTime? LastStateUtc => Ticks(ref _stateTicks);
    public DateTime? LastTableUtc => Ticks(ref _tableTicks);
    public long Received => _udp.Received;
    public long Sent => _udp.Sent;

    public DateTime? LastPongUtc => Ticks(ref _pongTicks);
    /// <summary>Round-trip time of the last answered ping.</summary>
    public TimeSpan? RoundTrip => Interlocked.Read(ref _rttMicros) is var us and >= 0 ? TimeSpan.FromMicroseconds(us) : null;

    /// <summary>The simulation is running: sim_state arrives (it sends none while paused).</summary>
    public bool IsAlive(DateTime nowUtc) => LastStateUtc is { } t && nowUtc - t <= AliveTimeout;

    /// <summary>The simulation answers (running or paused): a pong or a sim_state recently.</summary>
    public bool IsReachable(DateTime nowUtc) =>
        IsAlive(nowUtc) || LastPongUtc is { } t && nowUtc - t <= AliveTimeout + AliveTimeout;

    public event Action<SimState>? StateReceived;
    public event Action<ChannelTableMessage>? TableReceived;
    public event Action<SimEventMessage>? EventReceived;

    public void Start() => _udp.Start();

    /// <summary>FR4 result → the virtual UAV's target (ENU, metres above the scene origin).</summary>
    public void SendTarget(RelayCandidate candidate, bool degraded) => Send(new TargetWaypoint
    {
        Position = Position.Enu(candidate.Position.X, candidate.Position.Y, candidate.Position.Z),
        Degraded = degraded,
        PredictedMarginADb = candidate.LinkA.MarginDb,
        PredictedMarginBDb = candidate.LinkB.MarginDb,
    });

    /// <summary>Last valid node positions (start positions of the vehicles in the simulation).</summary>
    public void SendNodePositions(Vec3 a, Vec3 b) => Send(new NodePositions
    {
        A = Position.Enu(a.X, a.Y, a.Z),
        B = Position.Enu(b.X, b.Y, b.Z),
    });

    /// <summary>reset(full_flight, target) + start: the UAV takes off from vehicle A when the direct link is weak.</summary>
    public async Task StartMissionAsync(Vec3 target, CancellationToken ct = default)
    {
        Send(new ScenarioCommand { Action = "reset", Scenario = "full_flight", Target = Position.Enu(target.X, target.Y, target.Z) });
        await Task.Delay(100, ct);   // the reset is applied before the start
        Send(new ScenarioCommand { Action = "start" });
    }

    /// <summary>Asks the simulation for a pong (it answers while paused too).</summary>
    public void Ping() => Send(new Ping { Id = Interlocked.Read(ref _seq) + 1 });

    public void Pause() => Send(new ScenarioCommand { Action = "pause" });
    public void Resume() => Send(new ScenarioCommand { Action = "start" });

    public void Dispose() => _udp.Dispose();

    private void Send(Message m)
    {
        m.Seq = Interlocked.Increment(ref _seq);
        _udp.Send(m);
    }

    private void OnMessage(Message m)
    {
        long now = DateTime.UtcNow.Ticks;
        switch (m)
        {
            case SimState s:
                Volatile.Write(ref _state, s);
                Interlocked.Exchange(ref _stateTicks, now);
                StateReceived?.Invoke(s);
                break;
            case ChannelTableMessage t:
                Volatile.Write(ref _table, t);
                Interlocked.Exchange(ref _tableTicks, now);
                TableReceived?.Invoke(t);
                break;
            case Pong p:
                Interlocked.Exchange(ref _pongTicks, now);
                if (p.TPing > 0) Interlocked.Exchange(ref _rttMicros, (long)System.Math.Max(0, (MessageCodec.NowUnixMs() - p.TPing) * 1000));
                break;
            case SimEventMessage e:
                EventReceived?.Invoke(e);
                break;
        }
    }

    private static DateTime? Ticks(ref long field)
    {
        long t = Interlocked.Read(ref field);
        return t == 0 ? null : new DateTime(t, DateTimeKind.Utc);
    }
}
