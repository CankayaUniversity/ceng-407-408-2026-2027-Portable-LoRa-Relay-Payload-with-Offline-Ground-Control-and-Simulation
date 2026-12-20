using System.Net;
using System.Net.Sockets;

namespace RelaySim.Protocol;

/// <summary>
/// Local UDP endpoint: listens on one port and sends to a fixed remote endpoint. Used by the
/// simulator (listen 47001 → send 47002) and by the GCS / GcsStub (listen 47002 → send 47001).
/// Received messages are raised on a background thread.
/// </summary>
public sealed class UdpLink : IDisposable
{
    private readonly UdpClient _client;
    private readonly CancellationTokenSource _cts = new();
    private long _seq;
    private Task? _rx;

    public IPEndPoint Remote { get; set; }
    public int LocalPort { get; }

    public long Received { get; private set; }
    public long Sent { get; private set; }
    public long Malformed { get; private set; }
    public DateTime? LastReceivedUtc { get; private set; }

    public event Action<Message, IPEndPoint>? MessageReceived;
    public event Action<string>? DecodeError;

    public UdpLink(int localPort, string remoteHost, int remotePort)
    {
        LocalPort = localPort;
        var remoteIp = IPAddress.Parse(ResolveHost(remoteHost));
        // Same-machine setup (HIL laptop A): stay on loopback; otherwise listen on all interfaces.
        _client = new UdpClient(new IPEndPoint(IPAddress.IsLoopback(remoteIp) ? IPAddress.Loopback : IPAddress.Any, localPort));
        if (OperatingSystem.IsWindows())
        {
            // Ignore ICMP "port unreachable" resets when the peer is not running yet.
            const int SIO_UDP_CONNRESET = -1744830452;
            _client.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);
        }
        Remote = new IPEndPoint(remoteIp, remotePort);
    }

    private static string ResolveHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : host;

    public void Start() => _rx ??= Task.Run(ReceiveLoop);

    public void Send(Message m) => SendTo(m, Remote);

    /// <summary>Sends to <paramref name="to"/> instead of <see cref="Remote"/> (a pong to its pinger, an observer).</summary>
    public void SendTo(Message m, IPEndPoint to)
    {
        m.Seq = Interlocked.Increment(ref _seq);
        if (m.TSent == 0) m.TSent = MessageCodec.NowUnixMs();
        var bytes = MessageCodec.Encode(m);
        try
        {
            _client.Send(bytes, bytes.Length, to);
            Sent++;
        }
        catch (SocketException)
        {
            // Peer not listening: UDP is fire-and-forget; keep running.
        }
        catch (ObjectDisposedException)
        {
            // Link closed during shutdown while another thread was still publishing.
        }
    }

    private async Task ReceiveLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try
            {
                r = await _client.ReceiveAsync(_cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            var msg = MessageCodec.TryDecode(r.Buffer, out var err);
            if (msg is null)
            {
                Malformed++;
                DecodeError?.Invoke(err ?? "unknown");
                continue;
            }
            Received++;
            LastReceivedUtc = DateTime.UtcNow;
            MessageReceived?.Invoke(msg, r.RemoteEndPoint);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _client.Dispose();
        try { _rx?.Wait(500); } catch { /* shutting down */ }
    }
}
