using System.IO.Ports;
using System.Net.Sockets;

namespace Gcs.Core.Link;

/// <summary>A byte pipe to Node A: a USB/UART serial port, or TCP to the node emulator.</summary>
public interface ITransport : IAsyncDisposable
{
    /// <summary>Text for the connection bar, e.g. "COM5 @ 115200" or "tcp://127.0.0.1:47100".</summary>
    string Description { get; }
    Task OpenAsync(CancellationToken ct);
    /// <summary>Returns 0 when the other side closed the connection.</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
}

/// <summary>Node A on a USB/UART port, 8N1 without flow control (docs/serial-protocol.md).</summary>
public sealed class SerialPortTransport(string portName, int baudRate = SerialPortTransport.DefaultBaudRate) : ITransport
{
    public const int DefaultBaudRate = 115200;
    private SerialPort? _port;

    public string Description => $"{portName} @ {baudRate}";

    public static string[] AvailablePorts() => SerialPort.GetPortNames().OrderBy(p => p).ToArray();

    public Task OpenAsync(CancellationToken ct)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One) { Handshake = Handshake.None };
        _port.Open();
        return Task.CompletedTask;
    }

    // SerialPort's stream does not honour the token on Windows; closing the port ends a pending read.
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => Stream.ReadAsync(buffer, ct);
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Stream.WriteAsync(data, ct);

    private Stream Stream => _port?.BaseStream ?? throw new InvalidOperationException("Port is not open.");

    public ValueTask DisposeAsync()
    {
        _port?.Dispose();
        _port = null;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Node A emulator (tools/NodeEmulator) or a serial-to-TCP bridge.</summary>
public sealed class TcpTransport(string host, int port) : ITransport
{
    private TcpClient? _client;
    private NetworkStream? _stream;

    public string Description => $"tcp://{host}:{port}";

    public async Task OpenAsync(CancellationToken ct)
    {
        _client = new TcpClient { NoDelay = true };
        await _client.ConnectAsync(host, port, ct);
        _stream = _client.GetStream();
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => Stream.ReadAsync(buffer, ct);
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Stream.WriteAsync(data, ct);

    private NetworkStream Stream => _stream ?? throw new InvalidOperationException("Not connected.");

    public ValueTask DisposeAsync()
    {
        _stream?.Dispose();
        _client?.Dispose();
        _stream = null;
        _client = null;
        return ValueTask.CompletedTask;
    }
}

public static class TransportFactory
{
    public const int DefaultEmulatorPort = 47100;

    /// <summary>
    /// "COM5", "COM5:57600" → serial port; "tcp://127.0.0.1:47100" or "tcp://host" → TCP
    /// (port 47100 if omitted).
    /// </summary>
    public static ITransport Create(string address)
    {
        address = address.Trim();
        if (address.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = address[6..].TrimEnd('/');
            int colon = rest.LastIndexOf(':');
            if (colon < 0) return new TcpTransport(rest, DefaultEmulatorPort);
            if (!int.TryParse(rest[(colon + 1)..], out int port) || port is < 1 or > 65535)
                throw new FormatException($"Bad TCP port in '{address}'.");
            return new TcpTransport(rest[..colon], port);
        }

        var parts = address.Split(':');
        if (parts.Length is 1 or 2 && parts[0].Length > 0 && !parts[0].Contains('/'))
        {
            int baud = SerialPortTransport.DefaultBaudRate;
            if (parts.Length == 2 && (!int.TryParse(parts[1], out baud) || baud <= 0))
                throw new FormatException($"Bad baud rate in '{address}'.");
            return new SerialPortTransport(parts[0], baud);
        }
        throw new FormatException($"'{address}' is neither a serial port (COM5) nor tcp://host:port.");
    }
}
