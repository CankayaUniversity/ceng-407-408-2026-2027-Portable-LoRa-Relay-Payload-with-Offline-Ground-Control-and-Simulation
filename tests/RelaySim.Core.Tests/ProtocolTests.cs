using System.Diagnostics;
using System.Text;
using RelaySim.Core.Sim;
using RelaySim.Core.World;
using RelaySim.Protocol;

namespace RelaySim.Core.Tests;

public class ProtocolTests
{
    [Fact]
    public void TargetWaypoint_RoundTrip()
    {
        var m = new TargetWaypoint { Seq = 5, TSent = 123.5, Position = Position.Enu(10, -20, 35), Degraded = true, PredictedMarginADb = 12.5 };
        var back = Assert.IsType<TargetWaypoint>(MessageCodec.TryDecode(MessageCodec.Encode(m), out _));
        Assert.Equal(5, back.Seq);
        Assert.Equal(123.5, back.TSent);
        Assert.Equal(-20, back.Position.N);
        Assert.True(back.Degraded);
        Assert.Equal(12.5, back.PredictedMarginADb);
    }

    [Fact]
    public void ChannelTable_RoundTrip_UsesSnakeCase()
    {
        var m = new ChannelTableMessage
        {
            SimTime = 4.2, TableSeq = 21,
            Links = [new ChannelLinkEntry { Link = "AR", RssiDbm = -95.5, SnrDb = 3.1, PSuccess = 0.98, MarginDb = 15.6, Los = true, Buildings = 0, DistanceM = 240 }],
        };
        string json = MessageCodec.EncodeString(m);
        Assert.Contains("\"type\":\"channel_table\"", json);
        Assert.Contains("\"rssi_dbm\":-95.5", json);
        Assert.Contains("\"p_success\":0.98", json);
        var back = Assert.IsType<ChannelTableMessage>(MessageCodec.TryDecode(Encoding.UTF8.GetBytes(json), out _));
        Assert.Equal("AR", back.Links[0].Link);
        Assert.Equal(0.98, back.Links[0].PSuccess);
    }

    [Fact]
    public void FieldNames_MatchProtocolDocument()
    {
        string st = MessageCodec.EncodeString(new SimState { VE = 1, RollDeg = 2, TimeToTargetS = 3, PredictedRelayPdr = 0.9 });
        foreach (var key in new[] { "\"type\":\"sim_state\"", "\"ve\":", "\"roll_deg\":", "\"time_to_target_s\":", "\"predicted_relay_pdr\":", "\"t_sent\":" })
            Assert.Contains(key, st);
        string tw = MessageCodec.EncodeString(new TargetWaypoint { PredictedMarginADb = 1, PredictedMarginBDb = 2 });
        Assert.Contains("\"predicted_margin_a_db\":", tw);
        Assert.Contains("\"predicted_margin_b_db\":", tw);
        Assert.Contains("\"t_ping\":", MessageCodec.EncodeString(new Pong { TPing = 1 }));
    }

    [Fact]
    public void Decode_AcceptsTypeAnywhere_AndRejectsGarbage()
    {
        var json = """{"seq":1,"position":{"frame":"geo","lat":39.8,"lon":32.7,"alt":40},"type":"target_waypoint"}""";
        var m = Assert.IsType<TargetWaypoint>(MessageCodec.TryDecode(Encoding.UTF8.GetBytes(json), out _));
        Assert.Equal("geo", m.Position.Frame);
        Assert.Null(MessageCodec.TryDecode("not json"u8, out var err));
        Assert.NotNull(err);
        Assert.Null(MessageCodec.TryDecode("""{"type":"unknown_kind"}"""u8, out _));
    }

    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    [Fact]
    public void UdpBridge_AnswersPingToItsSender_AndPublishesToObservers()
    {
        var cfg = SimConfig.Load(Path.Combine(Repo(), "config", "sim-params.json"));
        cfg.Udp.ListenPort = 47131; cfg.Udp.GcsPort = 47132;
        var scene = SceneLoader.Load(Path.Combine(Repo(), "scenes", "campus-demo.json"));
        using var eng = new SimulationEngine(cfg, scene) { LoggingEnabled = false };
        using var bridge = new SimUdpBridge(eng);
        using var gcs = new UdpLink(47132, "127.0.0.1", 47131);
        using var observer = new UdpLink(47133, "127.0.0.1", 47131);   // e.g. the Node A emulator

        int gcsPongs = 0, observerPongs = 0, gcsStates = 0, observerStates = 0;
        gcs.MessageReceived += (m, _) => { if (m is Pong) Interlocked.Increment(ref gcsPongs); if (m is SimState) Interlocked.Increment(ref gcsStates); };
        observer.MessageReceived += (m, _) => { if (m is Pong) Interlocked.Increment(ref observerPongs); if (m is SimState) Interlocked.Increment(ref observerStates); };
        gcs.Start(); observer.Start();
        eng.StartThread();

        observer.Send(new Ping { Id = 1 });
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2000 && observerPongs == 0) Thread.Sleep(20);
        Assert.Equal(1, observerPongs);   // the pong goes to the pinger,
        Assert.Equal(0, gcsPongs);        // not to the GCS
        Assert.Contains(bridge.Observers, ep => ep.Port == 47133);

        eng.Reset(Scenario.FullFlight);
        eng.Start();
        sw.Restart();
        while (sw.ElapsedMilliseconds < 2000 && (gcsStates < 5 || observerStates < 5)) Thread.Sleep(20);
        Assert.True(gcsStates >= 5, "GCS gets sim_state");
        Assert.True(observerStates >= 5, "observer gets sim_state too");

        gcs.Send(new Ping { Id = 2 });   // the GCS itself is not an observer: no double messages
        sw.Restart();
        while (sw.ElapsedMilliseconds < 2000 && gcsPongs == 0) Thread.Sleep(20);
        Assert.DoesNotContain(bridge.Observers, ep => ep.Port == 47132);
        eng.Pause();
    }

    [Fact]
    public void UdpBridge_PingLatencyBelow50ms_AndTargetIsApplied()
    {
        var cfg = SimConfig.Load(Path.Combine(Repo(), "config", "sim-params.json"));
        cfg.Udp.ListenPort = 47101; cfg.Udp.GcsPort = 47102; // avoid clashing with a running app
        var scene = SceneLoader.Load(Path.Combine(Repo(), "scenes", "campus-demo.json"));
        using var eng = new SimulationEngine(cfg, scene) { LoggingEnabled = false };
        using var bridge = new SimUdpBridge(eng);
        using var gcs = new UdpLink(47102, "127.0.0.1", 47101);

        var rtts = new List<double>();
        var gotPong = new AutoResetEvent(false);
        ChannelTableMessage? table = null;
        gcs.MessageReceived += (m, _) =>
        {
            if (m is Pong p) { rtts.Add(MessageCodec.NowUnixMs() - p.TPing); gotPong.Set(); }
            if (m is ChannelTableMessage ct) table = ct;
        };
        gcs.Start();

        eng.Reset(Scenario.FullFlight);
        eng.Start(); // real-time thread drains commands and handles pongs via the bridge
        for (int i = 0; i < 20; i++)
        {
            gcs.Send(new Ping { Id = i });
            Assert.True(gotPong.WaitOne(1000), "pong not received");
        }
        Assert.True(rtts.Max() / 2 < 50, $"one-way latency {rtts.Max() / 2:F1} ms");

        gcs.Send(new TargetWaypoint { Position = Position.Enu(-150, -70, 20) });
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2000 && System.Math.Abs(eng.Snapshot.Target.X + 150) > 1e-6) Thread.Sleep(20);
        Assert.True(eng.Snapshot.HasTarget);
        Assert.Equal(-150, eng.Snapshot.Target.X, 6);

        sw.Restart();
        while (sw.ElapsedMilliseconds < 2000 && table is null) Thread.Sleep(20);
        Assert.NotNull(table);
        Assert.Equal(3, table!.Links.Count);
        eng.Pause();
    }
}
