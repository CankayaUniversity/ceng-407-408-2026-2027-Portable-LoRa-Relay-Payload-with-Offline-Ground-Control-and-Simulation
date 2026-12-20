using System.Collections.Concurrent;
using System.Net;
using RelaySim.Core.Math;
using RelaySim.Core.Rf;
using RelaySim.Protocol;

namespace RelaySim.Core.Sim;

/// <summary>
/// Connects a <see cref="SimulationEngine"/> to the GCS over local UDP (FR8):
/// receives target waypoints, scenario commands, node positions and pings; publishes the
/// simulator state (~20 Hz), the channel table (~5 Hz), events and pongs.
/// Besides the GCS, any program that pings from another endpoint (the Node A emulator, a logger)
/// gets the same messages for <see cref="ObserverTtl"/> after its last ping.
/// </summary>
public sealed class SimUdpBridge : IDisposable
{
    private readonly SimulationEngine _engine;
    private readonly UdpLink _link;
    private readonly ConcurrentDictionary<IPEndPoint, DateTime> _observers = new();

    /// <summary>An observer that has not pinged for this long stops getting messages.</summary>
    public static readonly TimeSpan ObserverTtl = TimeSpan.FromSeconds(5);

    /// <summary>Endpoints other than the GCS that pinged recently.</summary>
    public IReadOnlyCollection<IPEndPoint> Observers => _observers.Keys.ToArray();

    public UdpLink Link => _link;
    public event Action<string>? Log;

    public SimUdpBridge(SimulationEngine engine)
    {
        _engine = engine;
        var u = engine.Config.Udp;
        _link = new UdpLink(u.ListenPort, u.GcsHost, u.GcsPort);
        _link.MessageReceived += OnMessage;
        _link.DecodeError += e => Log?.Invoke($"UDP: malformed datagram ignored ({e})");
        engine.StateProduced += s => Publish(ToMessage(s));
        engine.ChannelTableProduced += ct => Publish(ToMessage(ct));
        engine.EventRaised += e => Publish(new SimEventMessage { SimTime = e.SimTime, Kind = e.Kind, Text = e.Message });
        _link.Start();
    }

    private void OnMessage(Message m, IPEndPoint from)
    {
        switch (m)
        {
            case Ping p:
                if (!from.Equals(_link.Remote)) _observers[from] = DateTime.UtcNow;
                _link.SendTo(new Pong { Id = p.Id, TPing = p.TSent }, from);
                break;
            case TargetWaypoint t:
                var target = ToEnu(t.Position);
                if (target is null) { Log?.Invoke("UDP: target_waypoint without a valid position ignored"); break; }
                _engine.SetTarget(target.Value);
                Log?.Invoke($"UDP: target {target.Value}" + (t.Degraded ? " (degraded)" : ""));
                break;
            case ScenarioCommand c:
                HandleCommand(c);
                break;
            case NodePositions n:
                _engine.SetNodePositions(n.A is null ? null : ToEnu(n.A), n.B is null ? null : ToEnu(n.B));
                break;
            case NodeDestination nd:
                if (nd.Node is not ("A" or "B" or "a" or "b")) { Log?.Invoke("UDP: node_destination needs node \"A\" or \"B\""); break; }
                _engine.SetNodeDestination(nd.Node[0], nd.Destination is null ? null : ToEnu(nd.Destination), nd.SpeedMps);
                break;
            default:
                Log?.Invoke($"UDP: unexpected message {m.GetType().Name} ignored");
                break;
        }
    }

    /// <summary>To the GCS and to every observer that pinged within <see cref="ObserverTtl"/>.</summary>
    private void Publish(Message m)
    {
        _link.Send(m);
        if (_observers.IsEmpty) return;
        var now = DateTime.UtcNow;
        foreach (var (ep, seen) in _observers)
        {
            if (now - seen > ObserverTtl) _observers.TryRemove(ep, out _);
            else _link.SendTo(m, ep);
        }
    }

    private void HandleCommand(ScenarioCommand c)
    {
        switch (c.Action.ToLowerInvariant())
        {
            case "start": _engine.Start(); break;
            case "pause": _engine.Pause(); break;
            case "reset":
                var sc = c.Scenario?.ToLowerInvariant() == "start_at_target" ? Scenario.StartAtTarget : Scenario.FullFlight;
                _engine.Reset(sc, c.Target is null ? null : ToEnu(c.Target));
                break;
            default:
                Log?.Invoke($"UDP: unknown scenario action '{c.Action}'");
                break;
        }
        Log?.Invoke($"UDP: command {c.Action} {c.Scenario}");
    }

    public Vec3? ToEnu(Position p)
    {
        var geo = _engine.Scene.Geo;
        if (p.Frame.Equals("geo", StringComparison.OrdinalIgnoreCase))
        {
            if (p.Lat is not { } lat || p.Lon is not { } lon || p.Alt is not { } alt) return null;
            if (lat is < -90 or > 90 || lon is < -180 or > 180) return null;
            return geo.ToEnu(lat, lon, alt + geo.OriginAlt);
        }
        if (p.E is not { } e || p.N is not { } n || p.U is not { } u) return null;
        if (!double.IsFinite(e) || !double.IsFinite(n) || !double.IsFinite(u)) return null;
        return new Vec3(e, n, u);
    }

    private Position ToPosition(Vec3 v)
    {
        var (lat, lon, alt) = _engine.Scene.Geo.ToGeo(v);
        return new Position { Frame = "enu", E = v.X, N = v.Y, U = v.Z, Lat = lat, Lon = lon, Alt = alt - _engine.Scene.Geo.OriginAlt };
    }

    private SimState ToMessage(SimSnapshot s)
    {
        var (r, p, y) = s.EulerDeg;
        return new SimState
        {
            SimTime = s.SimTime,
            Scenario = s.Scenario == Scenario.StartAtTarget ? "start_at_target" : "full_flight",
            Running = s.Running,
            Position = ToPosition(s.State.Position),
            VE = s.State.Velocity.X, VN = s.State.Velocity.Y, VU = s.State.Velocity.Z,
            RollDeg = r, PitchDeg = p, YawDeg = y,
            WindE = s.Wind.X, WindN = s.Wind.Y, WindU = s.Wind.Z,
            Target = s.HasTarget ? ToPosition(s.Target) : null,
            DistanceToTargetM = double.IsNaN(s.DistanceToTarget) ? null : s.DistanceToTarget,
            Arrived = s.Arrived,
            HoverStable = s.HoverStable,
            TimeToTargetS = s.TimeToTarget,
            LinkRestoreTimeS = s.LinkRestoreTime,
            PredictedRelayPdr = double.IsNaN(s.PredictedRelayPdr) ? null : s.PredictedRelayPdr,
            MissionPhase = s.Phase switch { MissionPhase.Standby => "standby", MissionPhase.LaunchPending => "launch_pending", MissionPhase.Returning => "returning", _ => "airborne" },
            LinkLostAtS = s.LinkLostAt,
            LaunchTimeS = s.LaunchTime,
            NodeA = ToNode(s.NodeA),
            NodeB = ToNode(s.NodeB),
        };
    }

    private NodeState? ToNode(NodeSnapshot? n) => n is null ? null : new NodeState
    {
        Position = ToPosition(n.Position),
        HeadingDeg = (System.Math.Atan2(n.Heading.X, n.Heading.Y) * 180 / System.Math.PI + 360) % 360,
        Moving = n.Moving,
        SpeedMps = n.SpeedMps,
        Destination = n.Destination is { } d ? ToPosition(d with { Z = n.Position.Z }) : null,
        RemainingM = n.Moving ? n.RemainingM : null,
    };

    public static ChannelTableMessage ToMessage(ChannelTable ct) => new()
    {
        SimTime = ct.SimTime,
        TableSeq = ct.Seq,
        Links = ct.Links.Select(l => new ChannelLinkEntry
        {
            Link = l.Link.ToString(),
            RssiDbm = System.Math.Round(l.RssiDbm, 2),
            SnrDb = System.Math.Round(l.SnrDb, 2),
            PSuccess = System.Math.Round(l.PacketSuccess, 4),
            MarginDb = System.Math.Round(l.MarginDb, 2),
            Los = l.LineOfSight,
            Buildings = l.BuildingsCrossed,
            Fresnel = l.Fresnel.ToString().ToLowerInvariant(),
            FresnelClearancePct = System.Math.Round(l.FresnelClearancePct, 1),
            DiffractionLossDb = System.Math.Round(l.DiffractionLossDb, 2),
            ObstacleLossDb = System.Math.Round(l.ObstacleLossDb, 2),
            DistanceM = System.Math.Round(l.DistanceM, 1),
        }).ToList(),
    };

    public void Dispose() => _link.Dispose();
}
