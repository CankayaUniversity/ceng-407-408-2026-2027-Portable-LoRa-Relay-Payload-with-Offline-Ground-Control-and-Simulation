using System.Diagnostics;
using RelaySim.Core.Math;
using RelaySim.Core.Rf;
using RelaySim.Core.World;

namespace Gcs.Core.Mission;

/// <summary>Result of one FR4 run, with the inputs it was made from.</summary>
public sealed record RelayAdvice(
    Vec3 NodeA,
    Vec3 NodeB,
    string PositionSource,
    LinkResult Direct,
    RelayPlan Plan,
    TimeSpan Elapsed,
    DateTime TimeUtc)
{
    public RelayCandidate? Aerial => Plan.Aerial;
    public RelayCandidate? Accessible => Plan.Accessible;
}

/// <summary>
/// FR4 in the GCS: runs the relay search of RelaySim.Core (<see cref="RelayPlanner"/>, the same
/// tested algorithm the simulation uses) on the offline scene, for the last known node positions.
/// </summary>
public sealed class RelayAdvisor
{
    public RelayAdvisor(CampusScene scene, RfParameters rf)
    {
        Scene = scene;
        Model = new PropagationModel(scene, rf);
        // Antenna height of the node vehicles, as the scene file gives it.
        AntennaAglM = System.Math.Max(0, scene.NodeA.Z - scene.Terrain.HeightAt(scene.NodeA.X, scene.NodeA.Y));
    }

    public CampusScene Scene { get; }
    public PropagationModel Model { get; }
    public double AntennaAglM { get; }

    /// <summary>A node antenna at (east, north): on the terrain plus <see cref="AntennaAglM"/>.</summary>
    public Vec3 OnGround(double east, double north) => new(east, north, Scene.Terrain.HeightAt(east, north) + AntennaAglM);

    /// <summary>
    /// GPS fix to scene ENU. The GPS altitude is not used: the terrain model gives the height, and
    /// GPS altitude is the least accurate part of a fix.
    /// </summary>
    public Vec3 FromGps(double lat, double lon)
    {
        var enu = Scene.Geo.ToEnu(lat, lon, Scene.Geo.OriginAlt);
        return OnGround(enu.X, enu.Y);
    }

    public (double Lat, double Lon, double AltMsl) ToGeo(Vec3 enu) => Scene.Geo.ToGeo(enu);

    public RelayAdvice Plan(Vec3 nodeA, Vec3 nodeB, string positionSource, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var direct = Model.Compute(RadioEndpoint.Vertical(nodeA), RadioEndpoint.Vertical(nodeB));
        ct.ThrowIfCancellationRequested();
        var plan = new RelayPlanner(Model).Plan(nodeA, nodeB);
        return new RelayAdvice(nodeA, nodeB, positionSource, direct, plan, sw.Elapsed, DateTime.UtcNow);
    }

    public Task<RelayAdvice> PlanAsync(Vec3 nodeA, Vec3 nodeB, string positionSource, CancellationToken ct = default) =>
        Task.Run(() => Plan(nodeA, nodeB, positionSource, ct), ct);
}
