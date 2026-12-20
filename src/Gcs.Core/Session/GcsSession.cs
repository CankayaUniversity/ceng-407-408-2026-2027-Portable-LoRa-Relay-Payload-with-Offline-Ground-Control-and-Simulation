using System.Text;
using Gcs.Core.Serial;

namespace Gcs.Core.Session;

/// <summary>Operator role (SRS FR5): the same application runs on both laptops.</summary>
public enum GcsRole
{
    /// <summary>Laptop A, Node A: every function, including relay calculation and the simulation link.</summary>
    Command,
    /// <summary>Laptop B, Node B: map, messaging console and health panel only.</summary>
    FieldOperator,
}

public enum AlertLevel { Info, Warning, Critical }

/// <summary>
/// An alert shown to the operator. <see cref="Key"/> identifies the condition (e.g. "battery:3"),
/// so the same condition is shown once and can be cleared when it ends.
/// </summary>
public sealed record GcsAlert(DateTime TimeUtc, AlertLevel Level, string Key, string Text);

public sealed class NodeStatus(byte id)
{
    public byte Id { get; } = id;
    public string Name => GcsSession.DisplayName(Id);
    public Telemetry? Last { get; internal set; }
    public DateTime? LastSeenUtc { get; internal set; }
    public bool LowBattery { get; internal set; }
}

public enum ChatDirection { Outgoing, Incoming }

public sealed class ChatEntry
{
    public required DateTime TimeUtc { get; init; }
    public required ChatDirection Direction { get; init; }
    public required byte From { get; init; }
    public required byte To { get; init; }
    public required ushort MessageId { get; init; }
    public required string Text { get; init; }
    public bool AckRequested { get; init; }

    /// <summary>Outgoing only: last state reported by Node A; null until the first TX_STATUS.</summary>
    public TxState? State { get; internal set; }
    public byte Retries { get; internal set; }

    /// <summary>Incoming only.</summary>
    public double? RssiDbm { get; init; }
    public double? SnrDb { get; init; }
    public bool ViaRelay { get; internal set; }
}

public sealed record LinkSample(double T, double RssiDbm, double SnrDb, byte PdrPct, LinkState State);

[Flags]
public enum GcsChange
{
    None = 0,
    Nodes = 1,
    Chat = 2,
    Alerts = 4,
    Links = 8,
    Config = 16,
}

/// <summary>
/// Everything the GCS window shows, built from the messages of Node A. No WPF here, so it can be
/// tested; the window calls <see cref="Apply"/> and the On… methods and redraws on <see cref="Changed"/>.
/// Not thread-safe: call it from one thread (the window's dispatcher).
/// </summary>
public sealed class GcsSession
{
    /// <summary>Battery must rise this far above the threshold before a low-battery alert clears.</summary>
    public const int BatteryHysteresisMv = 100;
    public const int MaxChatEntries = 500;
    public const int MaxLinkSamples = 2000;

    private readonly Dictionary<byte, NodeStatus> _nodes = new()
    {
        [NodeId.NodeA] = new NodeStatus(NodeId.NodeA),
        [NodeId.NodeB] = new NodeStatus(NodeId.NodeB),
        [NodeId.Relay] = new NodeStatus(NodeId.Relay),
    };
    private readonly List<ChatEntry> _chat = new();
    private readonly Dictionary<string, GcsAlert> _active = new();
    private readonly List<GcsAlert> _history = new();
    private readonly Dictionary<(byte From, byte To), List<LinkSample>> _linkHistory = new();
    private ushort _nextMessageId = 1;
    private DateTime? _startUtc;

    public GcsSession(GcsRole role = GcsRole.Command, ushort lowBatteryMv = 6400)
    {
        Role = role;
        LowBatteryMv = lowBatteryMv;
    }

    public GcsRole Role { get; set; }

    /// <summary>The node this GCS is plugged into: Node A in the command role, Node B in the field role.</summary>
    public byte SelfNode => Role == GcsRole.Command ? NodeId.NodeA : NodeId.NodeB;
    public ushort LowBatteryMv { get; private set; }
    public RadioConfig? RadioConfig { get; private set; }
    public LinkTable? Links { get; private set; }
    public string? Connection { get; private set; }

    public IReadOnlyCollection<NodeStatus> Nodes => _nodes.Values;
    public NodeStatus Node(byte id) => _nodes[id];
    public IReadOnlyList<ChatEntry> Chat => _chat;
    /// <summary>Conditions still true, most severe first.</summary>
    public IReadOnlyList<GcsAlert> ActiveAlerts =>
        _active.Values.OrderByDescending(a => a.Level).ThenByDescending(a => a.TimeUtc).ToList();
    /// <summary>Every alert raised or cleared, oldest first.</summary>
    public IReadOnlyList<GcsAlert> AlertHistory => _history;
    public IReadOnlyDictionary<(byte From, byte To), List<LinkSample>> LinkHistory => _linkHistory;

    public event Action<GcsChange>? Changed;
    public event Action<GcsAlert>? AlertRaised;
    /// <summary>A text message entered or received; for the message log.</summary>
    public event Action<ChatEntry, string>? ChatEvent;
    public event Action<Telemetry, DateTime>? TelemetryReceived;

    /// <summary>Seconds since the first connection; the time axis of the charts.</summary>
    public double SecondsSinceStart(DateTime nowUtc) => _startUtc is { } s ? (nowUtc - s).TotalSeconds : 0;

    /// <summary>Adds an outgoing message to the console and returns the frame to send.</summary>
    public TxRequest PrepareText(byte destination, string text, bool ackRequired, DateTime nowUtc)
    {
        text = text.Trim();
        if (text.Length == 0) throw new ArgumentException("Mesaj boş.");
        int bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > TxRequest.MaxTextBytes)
            throw new ArgumentException($"Mesaj {bytes} bayt; en fazla {TxRequest.MaxTextBytes} bayt (UTF-8) gönderilebilir.");

        ushort id = _nextMessageId++;
        if (_nextMessageId == 0) _nextMessageId = 1;
        var entry = new ChatEntry
        {
            TimeUtc = nowUtc, Direction = ChatDirection.Outgoing, From = SelfNode, To = destination,
            MessageId = id, Text = text, AckRequested = ackRequired,
        };
        AddChat(entry);
        ChatEvent?.Invoke(entry, "sent");
        Changed?.Invoke(GcsChange.Chat);
        return new TxRequest(destination, id, ackRequired, text);
    }

    /// <summary>Marks an outgoing message as failed when it could not be written to the port.</summary>
    public void MarkSendFailed(ushort messageId)
    {
        var entry = FindOutgoing(messageId);
        if (entry is null) return;
        entry.State = TxState.Failed;
        ChatEvent?.Invoke(entry, "write_failed");
        Changed?.Invoke(GcsChange.Chat);
    }

    public void OnConnected(string description, DateTime nowUtc)
    {
        _startUtc ??= nowUtc;
        Connection = description;
        var change = Clear("serial") | Clear("silence");
        Info($"Bağlandı: {description}", nowUtc);
        Changed?.Invoke(change | GcsChange.Alerts);
    }

    public void OnDisconnected(string reason, bool byOperator, DateTime nowUtc)
    {
        Connection = null;
        Clear("silence");
        if (byOperator)
            Info("Bağlantı kesildi", nowUtc);
        else
            Raise(AlertLevel.Critical, "serial", $"Seri bağlantı koptu: {reason}", nowUtc);
        Changed?.Invoke(GcsChange.Alerts);
    }

    public void OnSilence(bool silent, TimeSpan timeout, DateTime nowUtc)
    {
        if (silent)
            Raise(AlertLevel.Warning, "silence", FormattableString.Invariant($"{timeout.TotalSeconds:F0} s'dir bağlı düğümden ({DisplayName(SelfNode)}) veri gelmiyor"), nowUtc);
        else
            Clear("silence");
        Changed?.Invoke(GcsChange.Alerts);
    }

    public void Apply(NodeMessage message, DateTime nowUtc)
    {
        _startUtc ??= nowUtc;
        var change = message switch
        {
            Telemetry t => ApplyTelemetry(t, nowUtc),
            TxStatus s => ApplyTxStatus(s),
            RxIndication rx => ApplyRx(rx, nowUtc),
            Alert a => ApplyAlert(a, nowUtc),
            LinkTable lt => ApplyLinkTable(lt, nowUtc),
            RadioConfig c => ApplyConfig(c),
            _ => GcsChange.None,
        };
        if (change != GcsChange.None) Changed?.Invoke(change);
    }

    private GcsChange ApplyTelemetry(Telemetry t, DateTime nowUtc)
    {
        if (!_nodes.TryGetValue(t.Node, out var node))
            _nodes[t.Node] = node = new NodeStatus(t.Node);
        node.Last = t;
        node.LastSeenUtc = nowUtc;
        TelemetryReceived?.Invoke(t, nowUtc);

        var change = GcsChange.Nodes;
        if (t.BatteryMv < LowBatteryMv)
            change |= SetLowBattery(node, t.BatteryMv, nowUtc);
        else if (node.LowBattery && t.BatteryMv >= LowBatteryMv + BatteryHysteresisMv)
        {
            node.LowBattery = false;
            change |= Clear($"battery:{node.Id}");
        }
        if (!t.GpsFix)
            change |= Raise(AlertLevel.Warning, $"gps:{node.Id}", $"{node.Name}: GPS konumu yok", nowUtc);
        else
            change |= Clear($"gps:{node.Id}");
        return change;
    }

    private GcsChange SetLowBattery(NodeStatus node, int mv, DateTime nowUtc)
    {
        node.LowBattery = true;
        return Raise(AlertLevel.Critical, $"battery:{node.Id}",
            FormattableString.Invariant($"{node.Name}: düşük pil {mv / 1000.0:F2} V (eşik {LowBatteryMv / 1000.0:F2} V)"), nowUtc) | GcsChange.Nodes;
    }

    private GcsChange ApplyTxStatus(TxStatus s)
    {
        var entry = FindOutgoing(s.MessageId);
        if (entry is null) return GcsChange.None;
        // An ACK is final; a late "sent" report must not hide it.
        if (entry.State == TxState.Acked && s.State != TxState.Failed) return GcsChange.None;
        entry.State = s.State;
        entry.Retries = s.Retries;
        if (s.State == TxState.SentViaRelay) entry.ViaRelay = true;
        ChatEvent?.Invoke(entry, s.State.ToString());
        return GcsChange.Chat;
    }

    private GcsChange ApplyRx(RxIndication rx, DateTime nowUtc)
    {
        var entry = new ChatEntry
        {
            TimeUtc = nowUtc, Direction = ChatDirection.Incoming, From = rx.Source, To = rx.Destination,
            MessageId = rx.MessageId, Text = rx.Text, RssiDbm = rx.RssiDbm, SnrDb = rx.SnrDb, ViaRelay = rx.ViaRelay,
        };
        AddChat(entry);
        ChatEvent?.Invoke(entry, "received");
        return GcsChange.Chat;
    }

    private GcsChange ApplyAlert(Alert a, DateTime nowUtc)
    {
        string node = DisplayName(a.Node);
        switch (a.Code)
        {
            case AlertCode.LowBattery:
                if (!_nodes.TryGetValue(a.Node, out var status)) _nodes[a.Node] = status = new NodeStatus(a.Node);
                return SetLowBattery(status, a.Value, nowUtc);
            case AlertCode.LinkLost:
                return Raise(AlertLevel.Critical, LinkKey(a.Node, (byte)a.Value),
                    $"{LinkName(a.Node, (byte)a.Value)} linki koptu; mesajlar röle üzerinden gider", nowUtc);
            case AlertCode.LinkRestored:
            {
                var change = Clear(LinkKey(a.Node, (byte)a.Value));
                Info($"{LinkName(a.Node, (byte)a.Value)} linki geri geldi", nowUtc);
                return change | GcsChange.Alerts;
            }
            case AlertCode.BufferFull:
                return Raise(AlertLevel.Warning, $"buffer:{a.Node}", $"{node}: store-and-forward tamponu dolu", nowUtc);
            case AlertCode.GpsLost:
                return Raise(AlertLevel.Warning, $"gps:{a.Node}", $"{node}: GPS konumu yok", nowUtc);
            default:
                Info($"{node}: bilinmeyen uyarı {(byte)a.Code} ({a.Value})", nowUtc);
                return GcsChange.Alerts;
        }
    }

    private GcsChange ApplyLinkTable(LinkTable table, DateTime nowUtc)
    {
        Links = table;
        double t = SecondsSinceStart(nowUtc);
        foreach (var l in table.Links)
        {
            if (!_linkHistory.TryGetValue((l.From, l.To), out var list))
                _linkHistory[(l.From, l.To)] = list = new List<LinkSample>();
            list.Add(new LinkSample(t, l.RssiDbm, l.SnrDb, l.PdrPct, l.State));
            if (list.Count > MaxLinkSamples) list.RemoveRange(0, list.Count - MaxLinkSamples);
        }
        return GcsChange.Links;
    }

    private GcsChange ApplyConfig(RadioConfig c)
    {
        RadioConfig = c;
        LowBatteryMv = c.LowBatteryMv;
        return GcsChange.Config;
    }

    private ChatEntry? FindOutgoing(ushort id)
    {
        for (int i = _chat.Count - 1; i >= 0; i--)
            if (_chat[i].Direction == ChatDirection.Outgoing && _chat[i].MessageId == id)
                return _chat[i];
        return null;
    }

    private void AddChat(ChatEntry entry)
    {
        _chat.Add(entry);
        if (_chat.Count > MaxChatEntries) _chat.RemoveRange(0, _chat.Count - MaxChatEntries);
    }

    private GcsChange Raise(AlertLevel level, string key, string text, DateTime nowUtc)
    {
        if (_active.TryGetValue(key, out var existing) && existing.Level == level)
        {
            // Same condition still on: keep the time it started, show the latest value, log nothing new.
            if (existing.Text == text) return GcsChange.None;
            _active[key] = existing with { Text = text };
            return GcsChange.Alerts;
        }
        var alert = new GcsAlert(nowUtc, level, key, text);
        _active[key] = alert;
        _history.Add(alert);
        AlertRaised?.Invoke(alert);
        return GcsChange.Alerts;
    }

    private GcsChange Clear(string key) => _active.Remove(key) ? GcsChange.Alerts : GcsChange.None;

    /// <summary>An event of the GCS itself (FR4 result, simulation link): event list and alerts.csv, no strip entry.</summary>
    public void Note(AlertLevel level, string key, string text, DateTime nowUtc)
    {
        var alert = new GcsAlert(nowUtc, level, key, text);
        _history.Add(alert);
        AlertRaised?.Invoke(alert);
    }

    private void Info(string text, DateTime nowUtc)
    {
        var alert = new GcsAlert(nowUtc, AlertLevel.Info, "info", text);
        _history.Add(alert);
        AlertRaised?.Invoke(alert);
    }

    private static string LinkKey(byte a, byte b) => $"link:{System.Math.Min(a, b)}-{System.Math.Max(a, b)}";

    public static string DisplayName(byte id) => id switch
    {
        NodeId.NodeA => "Node A",
        NodeId.NodeB => "Node B",
        NodeId.Relay => "Röle",
        NodeId.Broadcast => "Hepsi",
        _ => $"Düğüm {id}",
    };

    public static string ShortName(byte id) => id switch
    {
        NodeId.NodeA => "A",
        NodeId.NodeB => "B",
        NodeId.Relay => "Röle",
        _ => id.ToString(),
    };

    public static string LinkName(byte a, byte b) => $"{ShortName(a)}–{ShortName(b)}";
}
