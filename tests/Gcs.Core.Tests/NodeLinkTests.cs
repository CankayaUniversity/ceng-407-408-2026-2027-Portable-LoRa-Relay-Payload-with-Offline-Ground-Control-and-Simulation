using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Gcs.Core.Link;
using Gcs.Core.Serial;
using NodeEmulator;

namespace Gcs.Core.Tests;

/// <summary>NodeLink talking to the Node A emulator over TCP on localhost.</summary>
public class NodeLinkTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Client_ReceivesTelemetryForAllNodesAndALinkTable()
    {
        await using var h = await Harness.StartAsync();

        await h.WaitForAsync<Telemetry>(t => t.Node == NodeId.NodeA);
        await h.WaitForAsync<Telemetry>(t => t.Node == NodeId.NodeB);
        var relay = await h.WaitForAsync<Telemetry>(t => t.Node == NodeId.Relay);
        var table = await h.WaitForAsync<LinkTable>(_ => true);

        Assert.InRange(relay.BatteryV, 6.0, 8.4);
        Assert.InRange(relay.Latitude, 39.81, 39.83);
        Assert.Equal(3, table.Links.Count);
        Assert.All(table.Links, l => Assert.NotEqual(LinkState.Down, l.State));
        Assert.True(h.Link.Counters.FramesReceived >= 4);
        Assert.Equal(0, h.Link.Counters.CrcErrors);
    }

    [Fact]
    public async Task TextToNodeB_GetsSentAckedAndAReply()
    {
        await using var h = await Harness.StartAsync();

        await h.Link.SendAsync(new TxRequest(NodeId.NodeB, 7, true, "merhaba"));

        var sent = await h.WaitForAsync<TxStatus>(s => s.MessageId == 7 && s.State != TxState.Acked);
        await h.WaitForAsync<TxStatus>(s => s.MessageId == 7 && s.State == TxState.Acked);
        var reply = await h.WaitForAsync<RxIndication>(_ => true);

        Assert.Equal(TxState.SentDirect, sent.State);
        Assert.Equal(NodeId.NodeB, reply.Source);
        Assert.False(reply.ViaRelay);
        Assert.Contains("merhaba", reply.Text);
        Assert.Equal(1, h.Link.Counters.FramesSent);
    }

    [Fact]
    public async Task LinkLoss_RaisesAnAlertAndRoutesThroughTheRelay()
    {
        await using var h = await Harness.StartAsync();
        await h.WaitForAsync<LinkTable>(_ => true);   // connection is up

        await h.Node.DropDirectLinkAsync();
        var alert = await h.WaitForAsync<Alert>(a => a.Code == AlertCode.LinkLost);
        await h.Link.SendAsync(new TxRequest(NodeId.NodeB, 8, false, "röle var mı?"));

        var sent = await h.WaitForAsync<TxStatus>(s => s.MessageId == 8);
        var reply = await h.WaitForAsync<RxIndication>(_ => true);
        var table = await h.WaitForAsync<LinkTable>(t => t.Links[0].State == LinkState.Down);

        Assert.Equal(NodeId.NodeB, alert.Value);
        Assert.Equal(TxState.SentViaRelay, sent.State);
        Assert.True(reply.ViaRelay);
        Assert.Equal((NodeId.NodeA, NodeId.NodeB), (table.Links[0].From, table.Links[0].To));
    }

    [Fact]
    public async Task DrainedBattery_RaisesALowBatteryAlert()
    {
        await using var h = await Harness.StartAsync();
        await h.WaitForAsync<LinkTable>(_ => true);

        await h.Node.DrainBatteryAsync(NodeId.Relay);

        var alert = await h.WaitForAsync<Alert>(a => a.Code == AlertCode.LowBattery);
        var telemetry = await h.WaitForAsync<Telemetry>(t => t.Node == NodeId.Relay && t.BatteryMv < 6400);
        Assert.Equal(NodeId.Relay, alert.Node);
        Assert.True(alert.Value < 6400);
        Assert.True(telemetry.StateOfChargePct < 20);
    }

    [Fact]
    public async Task ConfigIsAppliedAndEchoed()
    {
        await using var h = await Harness.StartAsync();
        var wanted = new RadioConfig(SpreadingFactor: 7, TxPowerDbm: 2);

        await h.Link.SendAsync(wanted);

        Assert.Equal(wanted, await h.WaitForAsync<RadioConfig>(_ => true));
        Assert.Equal(7, h.Node.Config.SpreadingFactor);
    }

    [Fact]
    public async Task ConfigRequest_IsAnsweredWithTheCurrentSettings()
    {
        await using var h = await Harness.StartAsync();

        await h.Link.SendAsync(new ConfigRequest());

        Assert.Equal(new RadioConfig(), await h.WaitForAsync<RadioConfig>(_ => true));
    }

    [Fact]
    public async Task ClosedConnection_IsReported()
    {
        await using var h = await Harness.StartAsync();
        await h.WaitForAsync<LinkTable>(_ => true);

        h.Node.CloseClient();

        Assert.True(await Task.WhenAny(h.Disconnected.Task, Task.Delay(Wait)) == h.Disconnected.Task, "no Disconnected event");
        Assert.False(h.Link.IsConnected);
    }

    [Fact]
    public async Task OperatorDisconnect_IsReportedOnce()
    {
        await using var h = await Harness.StartAsync();
        int count = 0;
        h.Link.Disconnected += _ => Interlocked.Increment(ref count);

        await h.Link.DisconnectAsync();
        await h.Link.DisconnectAsync();

        Assert.Equal("disconnected by the operator", await h.Disconnected.Task);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Silence_IsReportedWhenNoFramesArrive()
    {
        // A TCP server that accepts and says nothing, plus one corrupt frame.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            await using var link = new NodeLink(new TcpTransport("127.0.0.1", port), TimeSpan.FromMilliseconds(300));
            var silent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            link.SilenceChanged += s => { if (s) silent.TrySetResult(true); };

            var accept = listener.AcceptTcpClientAsync();
            await link.ConnectAsync();
            using var server = await accept;
            var bad = new Alert(NodeId.NodeA, AlertCode.GpsLost, 0).ToFrameBytes();
            bad[^1] ^= 0xFF;
            await server.GetStream().WriteAsync(bad);

            Assert.True(await Task.WhenAny(silent.Task, Task.Delay(Wait)) == silent.Task, "no SilenceChanged(true)");
            Assert.Equal(1, link.Counters.CrcErrors);
            Assert.Equal(0, link.Counters.FramesReceived);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData("tcp://127.0.0.1:47100", "tcp://127.0.0.1:47100")]
    [InlineData("tcp://localhost", "tcp://localhost:47100")]
    [InlineData("COM5", "COM5 @ 115200")]
    [InlineData("com3:57600", "com3 @ 57600")]
    public async Task Factory_ParsesAddresses(string address, string description)
    {
        await using var t = TransportFactory.Create(address);
        Assert.Equal(description, t.Description);
    }

    [Theory]
    [InlineData("tcp://host:99999")]
    [InlineData("COM5:fast")]
    [InlineData("http://x")]
    public void Factory_RejectsBadAddresses(string address)
    {
        Assert.Throws<FormatException>(() => TransportFactory.Create(address));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ConcurrentQueue<NodeMessage> _received = new();
        private readonly SemaphoreSlim _arrived = new(0);

        public required EmulatedNodeA Node { get; init; }
        public required NodeLink Link { get; init; }
        public TaskCompletionSource<string> Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<Harness> StartAsync()
        {
            var node = new EmulatedNodeA(port: 0, telemetryInterval: TimeSpan.FromMilliseconds(100), replyDelay: TimeSpan.FromMilliseconds(50));
            node.Start();
            var h = new Harness { Node = node, Link = new NodeLink(new TcpTransport("127.0.0.1", node.Port)) };
            h.Link.MessageReceived += m => { h._received.Enqueue(m); h._arrived.Release(); };
            h.Link.Disconnected += r => h.Disconnected.TrySetResult(r);
            await h.Link.ConnectAsync();
            return h;
        }

        /// <summary>Waits for a message of type T matching the predicate; earlier messages are discarded.</summary>
        public async Task<T> WaitForAsync<T>(Func<T, bool> match) where T : NodeMessage
        {
            var deadline = DateTime.UtcNow + Wait;
            while (DateTime.UtcNow < deadline)
            {
                while (_received.TryDequeue(out var m))
                    if (m is T t && match(t)) return t;
                await _arrived.WaitAsync(TimeSpan.FromMilliseconds(100));
            }
            throw new TimeoutException($"no {typeof(T).Name} within {Wait.TotalSeconds} s");
        }

        public async ValueTask DisposeAsync()
        {
            await Link.DisposeAsync();
            await Node.DisposeAsync();
        }
    }
}
