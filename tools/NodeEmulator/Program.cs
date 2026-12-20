// NodeEmulator: acts as Node A on TCP until the boards are ready.
// The GCS connects to tcp://127.0.0.1:47100 and gets the same frames it would get over USB/UART.
using System.Globalization;
using Gcs.Core.Link;
using Gcs.Core.Serial;
using NodeEmulator;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = System.Text.Encoding.UTF8;

int port = TransportFactory.DefaultEmulatorPort;
double intervalS = 5;
int simLocalPort = SimPositionFeed.DefaultLocalPort;
bool followSim = !args.Contains("--no-sim");
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--port") port = int.Parse(args[i + 1]);
    if (args[i] == "--interval") intervalS = double.Parse(args[i + 1]);
    if (args[i] == "--sim-port") simLocalPort = int.Parse(args[i + 1]);
}

await using var node = new EmulatedNodeA(port, TimeSpan.FromSeconds(intervalS));
node.Log += line => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}");
node.Start();

Console.WriteLine($"NodeEmulator: Node A on tcp://127.0.0.1:{node.Port}, telemetry every {intervalS} s");

// GPS positions follow the vehicles and the UAV of the simulation when it runs (--no-sim: fixed positions).
SimPositionFeed? feed = null;
if (followSim)
{
    try
    {
        feed = new SimPositionFeed(node, simLocalPort);
        feed.Log += line => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}");
        feed.Start();
        Console.WriteLine($"Positions: from the simulation when it runs ({feed.Description}), else fixed");
    }
    catch (System.Net.Sockets.SocketException ex)
    {
        Console.WriteLine($"Positions: fixed (UDP {simLocalPort} not available: {ex.Message})");
    }
}
using var feedScope = feed;
PrintHelp();

while (true)
{
    Console.Write("> ");
    var line = Console.ReadLine();
    if (line is null) break;
    var p = line.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (p.Length == 0) continue;
    try
    {
        switch (p[0])
        {
            case "drop": await node.DropDirectLinkAsync(); break;
            case "restore": await node.RestoreDirectLinkAsync(); break;
            case "drain": await node.DrainBatteryAsync(ParseNode(p)); break;
            case "charge": node.ChargeBattery(ParseNode(p)); break;
            case "close": node.CloseClient(); break;
            case "status": Console.WriteLine(node.Status()); break;
            case "quit" or "exit": return;
            default: PrintHelp(); break;
        }
    }
    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
    {
        Console.WriteLine(ex.Message);
    }
}

static byte ParseNode(string[] p) => p.ElementAtOrDefault(1) switch
{
    "a" => NodeId.NodeA,
    "b" => NodeId.NodeB,
    "relay" or "r" => NodeId.Relay,
    _ => throw new ArgumentException("node: a, b or relay"),
};

static void PrintHelp() => Console.WriteLine("""
    Commands:
      drop             A–B link lost (alert, messages to B go via the relay)
      restore          A–B link back
      drain a|b|relay  battery below the low-battery threshold (alert)
      charge a|b|relay battery full
      close            close the GCS connection (like pulling the USB cable)
      status           show the emulator state
      quit
    """);
