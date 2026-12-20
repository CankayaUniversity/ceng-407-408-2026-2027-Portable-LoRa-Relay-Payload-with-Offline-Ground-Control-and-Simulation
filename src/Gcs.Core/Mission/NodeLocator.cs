using Gcs.Core.Serial;
using Gcs.Core.Session;
using RelaySim.Core.Math;
using RelaySim.Protocol;

namespace Gcs.Core.Mission;

public enum PositionSource
{
    /// <summary>Node vehicle position in the simulation (HIL bench mode).</summary>
    Simulation,
    /// <summary>Last GPS fix in the node's telemetry (field mode).</summary>
    Gps,
    /// <summary>Node position written in the scene file; nothing better is known.</summary>
    SceneDefault,
}

public sealed record NodeFix(Vec3 Position, PositionSource Source);

/// <summary>Picks where Node A and Node B are, from the best source available.</summary>
public static class NodeLocator
{
    /// <summary>A sim_state older than this is not used.</summary>
    public static readonly TimeSpan SimFresh = TimeSpan.FromSeconds(3);
    /// <summary>A GPS fix older than this is not used.</summary>
    public static readonly TimeSpan GpsFresh = TimeSpan.FromMinutes(2);

    public static (NodeFix A, NodeFix B) Resolve(RelayAdvisor advisor, GcsSession session, SimState? sim, DateTime? simUtc, DateTime nowUtc)
    {
        bool simOk = sim is not null && simUtc is { } t && nowUtc - t <= SimFresh;
        return (
            Pick(advisor, session, NodeId.NodeA, simOk ? sim!.NodeA : null, advisor.Scene.NodeA, nowUtc),
            Pick(advisor, session, NodeId.NodeB, simOk ? sim!.NodeB : null, advisor.Scene.NodeB, nowUtc));
    }

    private static NodeFix Pick(RelayAdvisor advisor, GcsSession session, byte id, NodeState? sim, Vec3 sceneDefault, DateTime nowUtc)
    {
        if (sim?.Position is { E: { } e, N: { } n })
            return new NodeFix(advisor.OnGround(e, n), PositionSource.Simulation);
        var node = session.Node(id);
        if (node.Last is { GpsFix: true } t && node.LastSeenUtc is { } seen && nowUtc - seen <= GpsFresh)
            return new NodeFix(advisor.FromGps(t.Latitude, t.Longitude), PositionSource.Gps);
        return new NodeFix(sceneDefault, PositionSource.SceneDefault);
    }

    public static string Describe(PositionSource s) => s switch
    {
        PositionSource.Simulation => "simülasyon",
        PositionSource.Gps => "GPS telemetrisi",
        _ => "sahne varsayılanı",
    };

    public static string Describe(NodeFix a, NodeFix b) =>
        a.Source == b.Source ? Describe(a.Source) : $"A: {Describe(a.Source)}, B: {Describe(b.Source)}";
}
