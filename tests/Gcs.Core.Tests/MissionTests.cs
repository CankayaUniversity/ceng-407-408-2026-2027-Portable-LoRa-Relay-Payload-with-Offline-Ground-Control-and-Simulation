using System.Diagnostics;
using Gcs.Core.Mission;
using Gcs.Core.Serial;
using Gcs.Core.Session;
using RelaySim.Core.Math;
using RelaySim.Core.Sim;
using RelaySim.Core.World;
using RelaySim.Protocol;

namespace Gcs.Core.Tests;

public class MissionTests
{
    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private static readonly Lazy<(SimConfig Cfg, CampusScene Scene, RelayAdvisor Advisor)> Demo = new(() =>
    {
        var cfg = SimConfig.Load(Path.Combine(Repo(), "config", "sim-params.json"));
        var scene = SceneLoader.Load(Path.Combine(Repo(), "scenes", "campus-demo.json"));
        return (cfg, scene, new RelayAdvisor(scene, cfg.Rf));
    });

    private static readonly DateTime T0 = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    // ------------------------------------------------------------------ FR4

    [Fact]
    public void Advisor_FindsRelayBetterThanTheBlockedDirectLink()
    {
        var (_, scene, advisor) = Demo.Value;
        var r = advisor.Plan(scene.NodeA, scene.NodeB, "test");

        Assert.NotNull(r.Aerial);
        Assert.True(r.Aerial!.WorstMarginDb > r.Direct.MarginDb, "a relay must beat the direct link");
        Assert.True(r.Plan.CandidatesEvaluated > 100);
        if (!r.Plan.AerialDegraded)
        {
            // FR4 acceptance: margin ≥ 10 dB on both links.
            Assert.True(r.Aerial.LinkA.MarginDb >= 10);
            Assert.True(r.Aerial.LinkB.MarginDb >= 10);
        }
        Assert.Equal("test", r.PositionSource);
    }

    [Fact]
    public void Advisor_GpsFixMapsToTheSameGroundPoint()
    {
        var (_, scene, advisor) = Demo.Value;
        var ground = advisor.OnGround(-120, 85);
        var (lat, lon, _) = advisor.ToGeo(ground);

        var back = advisor.FromGps(lat, lon);

        Assert.Equal(ground.X, back.X, 3);
        Assert.Equal(ground.Y, back.Y, 3);
        Assert.Equal(scene.Terrain.HeightAt(-120, 85) + advisor.AntennaAglM, back.Z, 6);
    }

    // ------------------------------------------------------------------ link loss

    [Fact]
    public void LossDetector_UsesAveragedSimMarginWithHysteresis()
    {
        var d = new LinkLossDetector(launchMarginDb: 10, returnMarginDb: 15, averageS: 1);
        int lost = 0, restored = 0;
        d.LinkLost += _ => lost++;
        d.LinkRestored += _ => restored++;

        for (int i = 0; i <= 10; i++) d.OnSimMargin(i * 0.2, 25);
        Assert.Equal(0, lost);

        for (int i = 11; i <= 30; i++) d.OnSimMargin(i * 0.2, -5);   // blocked
        Assert.Equal(1, lost);
        Assert.True(d.Lost);

        for (int i = 31; i <= 50; i++) d.OnSimMargin(i * 0.2, 12);   // above launch, below return: still lost
        Assert.Equal(0, restored);

        for (int i = 51; i <= 70; i++) d.OnSimMargin(i * 0.2, 30);
        Assert.Equal(1, restored);
        Assert.Equal(1, lost);
        Assert.False(d.Lost);
    }

    [Fact]
    public void LossDetector_SingleBadSampleDoesNotTrigger()
    {
        var d = new LinkLossDetector(10, 15, averageS: 5);
        int lost = 0;
        d.LinkLost += _ => lost++;
        for (int i = 0; i < 25; i++) d.OnSimMargin(i * 0.2, 30);
        d.OnSimMargin(5.0, -10);   // one fade: average stays above 10 dB
        Assert.Equal(0, lost);
    }

    [Fact]
    public void LossDetector_SimResetClearsTheOutage()
    {
        var d = new LinkLossDetector(10, 15, averageS: 1);
        int restored = 0;
        d.LinkRestored += _ => restored++;
        for (int i = 0; i < 10; i++) d.OnSimMargin(10 + i * 0.2, -5);
        Assert.True(d.Lost);

        d.OnSimMargin(0, -5);   // sim time went back: reset, then lost again on this sample
        Assert.Equal(1, restored);
        Assert.True(d.Lost);
    }

    [Fact]
    public void LossDetector_FollowsNodeAAlertsForTheDirectLinkOnly()
    {
        var d = new LinkLossDetector();
        int lost = 0, restored = 0;
        d.LinkLost += _ => lost++;
        d.LinkRestored += _ => restored++;

        d.OnNodeAlert(new Alert(NodeId.NodeA, AlertCode.LinkLost, NodeId.Relay));   // A–relay: not the direct link
        Assert.Equal(0, lost);

        d.OnNodeAlert(new Alert(NodeId.NodeA, AlertCode.LinkLost, NodeId.NodeB));
        d.OnNodeAlert(new Alert(NodeId.NodeA, AlertCode.LinkLost, NodeId.NodeB));   // repeated: one outage
        Assert.Equal(1, lost);

        d.OnNodeAlert(new Alert(NodeId.NodeA, AlertCode.LinkRestored, NodeId.NodeB));
        Assert.Equal(1, restored);
        Assert.False(d.Lost);
    }

    // ------------------------------------------------------------------ node positions

    private static Telemetry Fix(byte node, double lat, double lon, bool fix = true) =>
        new(node, 1, 100, 7900, 80, 0, 32, 3, -90, 6, lat, lon, 930, fix, 0, 0);

    [Fact]
    public void Locator_PrefersSimulationThenGpsThenScene()
    {
        var (_, scene, advisor) = Demo.Value;
        var session = new GcsSession();

        var (a0, b0) = NodeLocator.Resolve(advisor, session, null, null, T0);
        Assert.Equal(PositionSource.SceneDefault, a0.Source);
        Assert.Equal(scene.NodeA, a0.Position);
        Assert.Equal(scene.NodeB, b0.Position);

        var gpsPoint = advisor.OnGround(30, -40);
        var (lat, lon, _) = advisor.ToGeo(gpsPoint);
        session.Apply(Fix(NodeId.NodeA, lat, lon), T0);
        session.Apply(Fix(NodeId.NodeB, lat, lon, fix: false), T0);   // no fix: not used

        var (a1, b1) = NodeLocator.Resolve(advisor, session, null, null, T0.AddSeconds(5));
        Assert.Equal(PositionSource.Gps, a1.Source);
        Assert.Equal(30, a1.Position.X, 3);
        Assert.Equal(-40, a1.Position.Y, 3);
        Assert.Equal(PositionSource.SceneDefault, b1.Source);

        var sim = new SimState
        {
            NodeA = new NodeState { Position = Position.Enu(-10, 5, 0) },
            NodeB = new NodeState { Position = Position.Enu(60, 70, 0) },
        };
        var (a2, b2) = NodeLocator.Resolve(advisor, session, sim, T0, T0.AddSeconds(1));
        Assert.Equal(PositionSource.Simulation, a2.Source);
        Assert.Equal(new Vec3(-10, 5, 0) with { Z = advisor.OnGround(-10, 5).Z }, a2.Position);
        Assert.Equal(PositionSource.Simulation, b2.Source);

        // A stale sim_state is not used; a stale GPS fix is not either.
        var (a3, _) = NodeLocator.Resolve(advisor, session, sim, T0, T0.AddSeconds(10));
        Assert.Equal(PositionSource.Gps, a3.Source);
        var (a4, _) = NodeLocator.Resolve(advisor, session, sim, T0, T0.AddMinutes(10));
        Assert.Equal(PositionSource.SceneDefault, a4.Source);
    }

    // ------------------------------------------------------------------ simulation link (FR8)

    [Fact]
    public async Task SimLink_PingsPausedSim_SendsTargetAndStartsMission()
    {
        var cfg = SimConfig.Load(Path.Combine(Repo(), "config", "sim-params.json"));
        cfg.Udp.ListenPort = 47111; cfg.Udp.GcsPort = 47112;   // avoid clashing with running apps
        cfg.Mission.AutoRelayPlanning = false;                   // the target comes from the GCS
        var scene = SceneLoader.Load(Path.Combine(Repo(), "scenes", "campus-demo.json"));
        using var eng = new SimulationEngine(cfg, scene) { LoggingEnabled = false };
        using var bridge = new SimUdpBridge(eng);
        eng.StartThread();   // paused, but commands and pings are handled
        var advisor = new RelayAdvisor(scene, cfg.Rf);
        using var sim = new SimLink(47112, "127.0.0.1", 47111);
        sim.Start();

        sim.Ping();
        await WaitFor(() => sim.IsReachable(DateTime.UtcNow), "pong");
        Assert.False(sim.IsAlive(DateTime.UtcNow));   // paused: no sim_state
        Assert.NotNull(sim.RoundTrip);

        var r = advisor.Plan(scene.NodeA, scene.NodeB, "test");
        Assert.NotNull(r.Aerial);
        sim.SendTarget(r.Aerial!, r.Plan.AerialDegraded);
        await WaitFor(() => eng.Snapshot.HasTarget && System.Math.Abs(eng.Snapshot.Target.X - r.Aerial!.Position.X) < 1e-6, "target applied");

        var a = advisor.OnGround(scene.NodeA.X + 5, scene.NodeA.Y);
        sim.SendNodePositions(a, scene.NodeB);
        await WaitFor(() => System.Math.Abs(eng.Scene.NodeA.X - a.X) < 1e-6, "node positions applied");

        await sim.StartMissionAsync(r.Aerial!.Position);
        await WaitFor(() => sim.IsAlive(DateTime.UtcNow) && sim.LastTable is not null, "sim_state and channel_table");
        Assert.True(sim.LastState!.Running);
        Assert.Equal(3, sim.LastTable!.Links.Count);
        Assert.Equal(r.Aerial.Position.X, sim.LastState.Target!.E!.Value, 6);
        eng.Pause();
    }

    [Fact]
    public async Task Emulator_GpsFollowsTheSimulationVehicles()
    {
        var cfg = SimConfig.Load(Path.Combine(Repo(), "config", "sim-params.json"));
        cfg.Udp.ListenPort = 47141; cfg.Udp.GcsPort = 47142;
        var scene = SceneLoader.Load(Path.Combine(Repo(), "scenes", "campus-demo.json"));
        using var eng = new SimulationEngine(cfg, scene) { LoggingEnabled = false };
        using var bridge = new SimUdpBridge(eng);
        await using var node = new NodeEmulator.EmulatedNodeA(port: 0, telemetryInterval: TimeSpan.FromMilliseconds(100));
        node.Start();
        using var feed = new NodeEmulator.SimPositionFeed(node, localPort: 47143, simPort: 47141);
        feed.Start();

        // The vehicles stand somewhere the emulator's fixed positions are not.
        var a = new Vec3(-60, 40, 0);
        var b = new Vec3(90, -30, 0);
        eng.SetNodePositions(a, b);
        eng.Reset(Scenario.FullFlight);
        eng.Start();
        await WaitFor(() => feed.StatesReceived > 3 && System.Math.Abs(node.PositionOf(NodeId.NodeB).East - b.X) < 1e-6, "sim_state at the emulator");

        // What the GCS gets: Node B's GPS fix maps back to the vehicle in the simulation.
        var telemetry = new TaskCompletionSource<Telemetry>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = new Link.NodeLink(new Link.TcpTransport("127.0.0.1", node.Port));
        link.MessageReceived += m => { if (m is Telemetry { Node: NodeId.NodeB } t) telemetry.TrySetResult(t); };
        await link.ConnectAsync();
        var fix = await telemetry.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var advisor = new RelayAdvisor(scene, cfg.Rf);
        var enu = advisor.FromGps(fix.Latitude, fix.Longitude);
        Assert.Equal(b.X, enu.X, 0);   // lat/lon are rounded to 1e-7° (≈ 1 cm)
        Assert.Equal(b.Y, enu.Y, 0);
        Assert.Contains(bridge.Observers, ep => ep.Port == 47143);
        eng.Pause();
    }

    private static async Task WaitFor(Func<bool> condition, string what, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(20);
        }
    }
}
