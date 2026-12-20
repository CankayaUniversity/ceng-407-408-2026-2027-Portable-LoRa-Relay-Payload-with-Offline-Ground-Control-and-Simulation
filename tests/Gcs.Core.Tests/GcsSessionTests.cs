using Gcs.Core.Link;
using Gcs.Core.Serial;
using Gcs.Core.Session;
using NodeEmulator;

namespace Gcs.Core.Tests;

public class GcsSessionTests
{
    private static readonly DateTime T0 = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void OutgoingMessage_FollowsItsStatusReports()
    {
        var s = new GcsSession();
        var req = s.PrepareText(NodeId.NodeB, "  merhaba  ", true, T0);

        Assert.Equal("merhaba", req.Text);
        Assert.Null(s.Chat[0].State);

        s.Apply(new TxStatus(req.MessageId, TxState.SentViaRelay, 1), T0);
        Assert.Equal(TxState.SentViaRelay, s.Chat[0].State);
        Assert.True(s.Chat[0].ViaRelay);

        s.Apply(new TxStatus(req.MessageId, TxState.Acked, 1), T0);
        s.Apply(new TxStatus(req.MessageId, TxState.SentDirect, 0), T0);   // late duplicate
        Assert.Equal(TxState.Acked, s.Chat[0].State);
        Assert.Equal(1, s.Chat[0].Retries);
    }

    [Fact]
    public void FieldRole_SendsFromNodeB()
    {
        var s = new GcsSession(GcsRole.FieldOperator);
        s.PrepareText(NodeId.NodeA, "A duyuyor musun?", false, T0);

        Assert.Equal(NodeId.NodeB, s.Chat[0].From);
        Assert.Equal("Röle", s.Node(NodeId.Relay).Name);
    }

    [Fact]
    public void MessageIds_AreUniqueAndTextIsChecked()
    {
        var s = new GcsSession();
        var a = s.PrepareText(NodeId.NodeB, "1", false, T0);
        var b = s.PrepareText(NodeId.NodeB, "2", false, T0);

        Assert.NotEqual(a.MessageId, b.MessageId);
        Assert.Throws<ArgumentException>(() => s.PrepareText(NodeId.NodeB, "   ", false, T0));
        Assert.Throws<ArgumentException>(() => s.PrepareText(NodeId.NodeB, new string('ş', 101), false, T0));
        Assert.Equal(2, s.Chat.Count);
    }

    [Fact]
    public void IncomingMessage_IsAddedWithSignalQuality()
    {
        var s = new GcsSession();
        s.Apply(new RxIndication(NodeId.NodeB, NodeId.NodeA, 4, -117.2, -3.5, true, "tamam"), T0);

        var e = Assert.Single(s.Chat);
        Assert.Equal(ChatDirection.Incoming, e.Direction);
        Assert.Equal(-117.2, e.RssiDbm);
        Assert.True(e.ViaRelay);
    }

    [Fact]
    public void LowBattery_RaisesOnceAndClearsWithHysteresis()
    {
        var s = new GcsSession();
        int raised = 0;
        s.AlertRaised += a => { if (a.Key == "battery:3") raised++; };

        s.Apply(Telemetry(NodeId.Relay, 6350), T0);
        s.Apply(Telemetry(NodeId.Relay, 6340), T0.AddSeconds(5));
        Assert.True(s.Node(NodeId.Relay).LowBattery);
        var active = Assert.Single(s.ActiveAlerts, a => a.Key == "battery:3" && a.Level == AlertLevel.Critical);
        Assert.Contains("6.34 V", active.Text);   // latest value
        Assert.Equal(T0, active.TimeUtc);          // time it started

        s.Apply(Telemetry(NodeId.Relay, 6450), T0.AddSeconds(10));   // above threshold, inside hysteresis
        Assert.True(s.Node(NodeId.Relay).LowBattery);

        s.Apply(Telemetry(NodeId.Relay, 6500), T0.AddSeconds(15));
        Assert.False(s.Node(NodeId.Relay).LowBattery);
        Assert.DoesNotContain(s.ActiveAlerts, a => a.Key == "battery:3");
        Assert.Equal(1, raised);   // logged once, not on every telemetry
    }

    [Fact]
    public void LinkLostAndRestored_AlertsFromNodeA()
    {
        var s = new GcsSession();
        s.Apply(new Alert(NodeId.NodeA, AlertCode.LinkLost, NodeId.NodeB), T0);

        var alert = Assert.Single(s.ActiveAlerts);
        Assert.Equal(AlertLevel.Critical, alert.Level);
        Assert.Contains("A–B", alert.Text);

        s.Apply(new Alert(NodeId.NodeA, AlertCode.LinkRestored, NodeId.NodeB), T0.AddSeconds(30));
        Assert.Empty(s.ActiveAlerts);
        Assert.Contains(s.AlertHistory, a => a.Level == AlertLevel.Info && a.Text.Contains("geri geldi"));
    }

    [Fact]
    public void SerialLossAndSilence_AreAlertsUntilReconnected()
    {
        var s = new GcsSession();
        s.OnConnected("tcp://127.0.0.1:47100", T0);
        s.OnSilence(true, TimeSpan.FromSeconds(15), T0.AddSeconds(16));
        Assert.Contains(s.ActiveAlerts, a => a.Key == "silence");

        s.OnDisconnected("connection closed by Node A", byOperator: false, T0.AddSeconds(20));
        Assert.Equal("serial", Assert.Single(s.ActiveAlerts).Key);

        s.OnConnected("tcp://127.0.0.1:47100", T0.AddSeconds(30));
        Assert.Empty(s.ActiveAlerts);

        s.OnDisconnected("disconnected by the operator", byOperator: true, T0.AddSeconds(40));
        Assert.Empty(s.ActiveAlerts);
    }

    [Fact]
    public void LinkTables_BuildAHistoryPerLink()
    {
        var s = new GcsSession();
        for (int i = 0; i < 3; i++)
            s.Apply(new LinkTable([
                new LinkEntry(NodeId.NodeA, NodeId.NodeB, -110 - i, 1, 97, LinkState.Ok),
                new LinkEntry(NodeId.NodeA, NodeId.Relay, -88, 7, 100, LinkState.Ok),
            ]), T0.AddSeconds(5 * i));

        var ab = s.LinkHistory[(NodeId.NodeA, NodeId.NodeB)];
        Assert.Equal([0.0, 5.0, 10.0], ab.Select(x => x.T));
        Assert.Equal(-112, ab[^1].RssiDbm);
        Assert.Equal(2, s.Links!.Links.Count);
    }

    [Fact]
    public void ConfigFromNodeA_SetsTheBatteryThreshold()
    {
        var s = new GcsSession();
        s.Apply(new RadioConfig(LowBatteryMv: 6600), T0);
        s.Apply(Telemetry(NodeId.NodeB, 6550), T0);

        Assert.Equal(6600, s.LowBatteryMv);
        Assert.True(s.Node(NodeId.NodeB).LowBattery);
    }

    [Fact]
    public void CsvLog_WritesMessagesTelemetryAndAlerts()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gcs-log-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = new GcsSession();
            using (var log = new GcsCsvLog(dir))
            {
                log.Attach(s);
                var req = s.PrepareText(NodeId.NodeB, "virgül, \"tırnak\"", true, T0);
                s.Apply(new TxStatus(req.MessageId, TxState.Acked, 0), T0);
                s.Apply(Telemetry(NodeId.Relay, 6300), T0);
            }

            var messages = File.ReadAllLines(Path.Combine(dir, "messages.csv"));
            Assert.Equal(3, messages.Length);
            Assert.EndsWith("\"virgül, \"\"tırnak\"\"\"", messages[1]);
            Assert.Contains(",Acked,", messages[2]);

            var telemetry = File.ReadAllLines(Path.Combine(dir, "telemetry.csv"));
            Assert.Equal(2, telemetry.Length);
            Assert.Contains(",Röle,", telemetry[1]);
            Assert.Contains(",6.300,", telemetry[1]);

            Assert.Contains(File.ReadAllLines(Path.Combine(dir, "alerts.csv")), l => l.Contains("battery:3"));
            Assert.Equal([0xEF, 0xBB, 0xBF], File.ReadAllBytes(Path.Combine(dir, "messages.csv"))[..3]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Session_FedByTheEmulator_ShowsAllNodesAndTheReply()
    {
        await using var node = new EmulatedNodeA(0, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(50));
        node.Start();
        var s = new GcsSession();
        var gate = new object();
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = new NodeLink(new TcpTransport("127.0.0.1", node.Port));
        link.MessageReceived += m =>
        {
            lock (gate)
            {
                s.Apply(m, DateTime.UtcNow);
                if (m is RxIndication) replied.TrySetResult();
            }
        };
        await link.ConnectAsync();

        TxRequest req;
        lock (gate) req = s.PrepareText(NodeId.NodeB, "test", true, DateTime.UtcNow);
        await link.SendAsync(req);
        Assert.Same(replied.Task, await Task.WhenAny(replied.Task, Task.Delay(5000)));
        await Task.Delay(300);   // at least one telemetry round

        lock (gate)
        {
            Assert.All(new[] { NodeId.NodeA, NodeId.NodeB, NodeId.Relay }, id => Assert.NotNull(s.Node(id).Last));
            Assert.Equal(TxState.Acked, s.Chat.First(c => c.Direction == ChatDirection.Outgoing).State);
            Assert.Contains(s.Chat, c => c.Direction == ChatDirection.Incoming && c.Text.Contains("test"));
        }
    }

    private static Telemetry Telemetry(byte node, ushort mv) =>
        FrameTests.SampleTelemetry() with { Node = node, BatteryMv = mv };
}
