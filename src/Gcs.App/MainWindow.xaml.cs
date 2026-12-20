using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Gcs.Core.Link;
using Gcs.Core.Serial;
using Gcs.Core.Session;
using RelaySim.Core.Sim;

namespace Gcs.App;

/// <summary>
/// GCS window (SRS FR5): connection to Node A, messaging console, health panel, link charts and
/// alerts; offline map, FR4 relay calculation and simulation link (MainWindow.Mission.cs).
/// Command line: --role command|field, --connect &lt;address&gt;, --send "text", --scene file.json,
/// --sim (open the simulation link), --plan (run FR4), --mission (plan, then reset + start the
/// simulation), --log-dir &lt;folder&gt;, --screenshot file.png --after seconds.
/// </summary>
public partial class MainWindow : Window
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly byte[] CardNodes = [NodeId.NodeA, NodeId.NodeB, NodeId.Relay];

    private readonly GcsSession _session = new();
    private readonly GcsCsvLog _log;
    private readonly LinkCharts _charts = new();
    private readonly Dictionary<byte, NodeCard> _cards = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private NodeLink? _link;
    private bool _disconnectRequested;
    private bool _closing;
    private int _chatCountShown = -1;

    public MainWindow()
    {
        InitializeComponent();

        string logDir = Arg("--log-dir") ?? Path.Combine(RepoPaths.Root, "logs", "gcs", DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv));
        _log = new GcsCsvLog(logDir);
        _log.Attach(_session);
        LogText.Text = $"messages.csv, telemetry.csv, alerts.csv\n{logDir}";

        foreach (byte id in CardNodes)
        {
            var card = new NodeCard(GcsSession.DisplayName(id));
            _cards[id] = card;
            NodeCards.Children.Add(card.Root);
        }
        for (int sf = 7; sf <= 12; sf++) SfBox.Items.Add(new ComboBoxItem { Content = $"SF{sf}", Tag = sf });
        SfBox.SelectedIndex = 2;   // SF9
        RssiPlot.Model = _charts.Rssi;
        PdrPlot.Model = _charts.Pdr;

        _session.Changed += OnSessionChanged;
        _session.AlertRaised += a => AddEvent(a);
        _clock.Tick += (_, _) => RefreshClock();
        _clock.Start();
        InitMission();

        FillAddresses();
        if (Arg("--role") is "field") RoleField.IsChecked = true;
        UpdateRole();
        UpdateConnectionUi();
        RefreshAll();
        UpdateByteCount();

        Loaded += async (_, _) =>
        {
            await LoadSceneAsync();
            await ApplyCommandLineAsync();
        };
        Closing += async (_, _) =>
        {
            _closing = true;
            _disconnectRequested = true;
            _mapTimer.Stop();
            _sim?.Dispose();
            _sim = null;
            if (_link is not null) await _link.DisposeAsync();
            _log.Dispose();
        };
    }

    // ------------------------------------------------------------------ connection

    private void FillAddresses(string? select = null)
    {
        select ??= AddressBox.SelectedItem as string;
        AddressBox.Items.Clear();
        foreach (var port in SerialPortTransport.AvailablePorts()) AddressBox.Items.Add(port);
        AddressBox.Items.Add($"tcp://127.0.0.1:{TransportFactory.DefaultEmulatorPort}");
        if (select is not null && !AddressBox.Items.Contains(select)) AddressBox.Items.Add(select);
        AddressBox.SelectedItem = select ?? AddressBox.Items[0];
    }

    private void RefreshPorts_Click(object sender, RoutedEventArgs e) => FillAddresses();

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_link is not null) await DisconnectAsync();
        else if (AddressBox.SelectedItem is string address) await ConnectAsync(address);
    }

    private async Task ConnectAsync(string address)
    {
        ITransport transport;
        try { transport = TransportFactory.Create(address); }
        catch (FormatException ex)
        {
            AddEvent(new GcsAlert(DateTime.UtcNow, AlertLevel.Warning, "address", ex.Message));
            return;
        }

        var link = new NodeLink(transport);
        link.MessageReceived += m => Dispatcher.BeginInvoke(() =>
        {
            _session.Apply(m, DateTime.UtcNow);
            OnNodeMessage(m);
        });
        link.DecodeError += err => Dispatcher.BeginInvoke(() =>
            AddEvent(new GcsAlert(DateTime.UtcNow, AlertLevel.Warning, "decode", $"Çözülemeyen çerçeve: {err}")));
        link.SilenceChanged += silent => Dispatcher.BeginInvoke(() => _session.OnSilence(silent, link.SilenceTimeout, DateTime.UtcNow));
        link.Disconnected += reason => Dispatcher.BeginInvoke(() => OnDisconnected(link, reason));

        ConnectButton.IsEnabled = false;
        ConnectButton.Content = "Bağlanıyor…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await link.ConnectAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            await link.DisposeAsync();
            AddEvent(new GcsAlert(DateTime.UtcNow, AlertLevel.Critical, "connect",
                $"{transport.Description} bağlanamadı: {(ex is OperationCanceledException ? "zaman aşımı" : ex.Message)}"));
            UpdateConnectionUi();
            return;
        }

        _link = link;
        _disconnectRequested = false;
        _session.OnConnected(link.Description, DateTime.UtcNow);
        UpdateConnectionUi();
        try { await link.SendAsync(new ConfigRequest()); }   // Node A answers with its radio settings
        catch (Exception) { /* a lost connection is reported by Disconnected */ }
    }

    private async Task DisconnectAsync()
    {
        if (_link is null) return;
        _disconnectRequested = true;
        await _link.DisconnectAsync();
    }

    private void OnDisconnected(NodeLink link, string reason)
    {
        if (_closing || !ReferenceEquals(link, _link)) return;
        _link = null;
        _session.OnDisconnected(reason, _disconnectRequested, DateTime.UtcNow);
        _ = link.DisposeAsync().AsTask();
        UpdateConnectionUi();
    }

    private void UpdateConnectionUi()
    {
        bool connected = _link is not null;
        ConnectButton.IsEnabled = true;
        ConnectButton.Content = connected ? "Bağlantıyı kes" : "Bağlan";
        AddressBox.IsEnabled = !connected;
        SendButton.IsEnabled = connected;
        ConfigButton.IsEnabled = connected;
        UpdateSubtitle();
        RefreshCounters();
    }

    // ------------------------------------------------------------------ role

    private void Role_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) UpdateRole();
    }

    private void UpdateRole()
    {
        _session.Role = RoleField.IsChecked == true ? GcsRole.FieldOperator : GcsRole.Command;
        bool command = _session.Role == GcsRole.Command;
        // The other end of the direct link is the default destination.
        var first = (ComboBoxItem)DestinationBox.Items[0];
        first.Content = command ? "Node B" : "Node A";
        first.Tag = (command ? NodeId.NodeB : NodeId.NodeA).ToString(Inv);
        RadioGroup.Visibility = command ? Visibility.Visible : Visibility.Collapsed;
        ChartsPanel.Visibility = command ? Visibility.Visible : Visibility.Collapsed;
        ChartsRow.Height = command ? new GridLength(250) : new GridLength(0);
        UpdateSubtitle();
        if (IsLoaded) UpdateMissionUi();
    }

    private void UpdateSubtitle()
    {
        string role = _session.Role == GcsRole.Command ? "Komuta rolü (Node A)" : "Saha operatörü rolü (Node B)";
        string conn = _link is null ? "bağlı değil" : _link.Description;
        SubText.Text = $"{role} · {conn} · çevrimdışı";
    }

    // ------------------------------------------------------------------ messaging

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendTextAsync();

    private async void MessageInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SendTextAsync();
        }
    }

    private void MessageInput_TextChanged(object sender, TextChangedEventArgs e) => UpdateByteCount();

    private void UpdateByteCount()
    {
        int bytes = Encoding.UTF8.GetByteCount(MessageInput.Text.Trim());
        ByteCountText.Text = $"{bytes}/{TxRequest.MaxTextBytes} bayt";
        ByteCountText.Foreground = bytes > TxRequest.MaxTextBytes ? NodeCard.Bad : NodeCard.Muted;
    }

    private async Task SendTextAsync(string? text = null)
    {
        if (_link is null) return;
        byte destination = byte.Parse((string)((ComboBoxItem)DestinationBox.SelectedItem).Tag, Inv);
        TxRequest request;
        try { request = _session.PrepareText(destination, text ?? MessageInput.Text, AckBox.IsChecked == true, DateTime.UtcNow); }
        catch (ArgumentException ex)
        {
            AddEvent(new GcsAlert(DateTime.UtcNow, AlertLevel.Warning, "message", ex.Message));
            return;
        }
        if (text is null) MessageInput.Clear();

        try { await _link.SendAsync(request); }
        catch (Exception ex)
        {
            _session.MarkSendFailed(request.MessageId);
            AddEvent(new GcsAlert(DateTime.UtcNow, AlertLevel.Warning, "message", $"Mesaj #{request.MessageId} yazılamadı: {ex.Message}"));
        }
    }

    // ------------------------------------------------------------------ radio config

    private async void SendConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_link is null) return;
        if (!sbyte.TryParse(PowerBox.Text, NumberStyles.Integer, Inv, out sbyte power) || power is < -9 or > 22)
        {
            AddEvent(new GcsAlert(DateTime.UtcNow, AlertLevel.Warning, "config", "Güç −9 ile 22 dBm arasında olmalı (SX1262)."));
            return;
        }
        if (!double.TryParse(LowBatteryBox.Text, NumberStyles.Float, Inv, out double lowV) || lowV is < 5.5 or > 8.4)
        {
            AddEvent(new GcsAlert(DateTime.UtcNow, AlertLevel.Warning, "config", "Düşük pil eşiği 5.5–8.4 V olmalı (2S)."));
            return;
        }
        var config = new RadioConfig(SpreadingFactor: (byte)(int)((ComboBoxItem)SfBox.SelectedItem).Tag, TxPowerDbm: power,
            LowBatteryMv: (ushort)System.Math.Round(lowV * 1000));
        await _link.SendAsync(config);
        ConfigText.Text = "Gönderildi, Node A'nın onayı bekleniyor…";
    }

    // ------------------------------------------------------------------ refresh

    private void OnSessionChanged(GcsChange change)
    {
        var now = DateTime.UtcNow;
        if (change.HasFlag(GcsChange.Nodes)) RefreshNodes(now);
        if (change.HasFlag(GcsChange.Chat)) RefreshChat();
        if (change.HasFlag(GcsChange.Alerts)) RefreshAlerts();
        if (change.HasFlag(GcsChange.Links)) RefreshLinks(now);
        if (change.HasFlag(GcsChange.Config)) RefreshConfig();
    }

    private void RefreshAll()
    {
        var now = DateTime.UtcNow;
        RefreshNodes(now);
        RefreshChat();
        RefreshAlerts();
        RefreshLinks(now);
        RefreshConfig();
    }

    private void RefreshClock()
    {
        var now = DateTime.UtcNow;
        RefreshNodes(now);
        RefreshCounters();
    }

    private void RefreshNodes(DateTime now)
    {
        foreach (var (id, card) in _cards) card.Update(_session.Node(id), now);
    }

    private void RefreshCounters()
    {
        if (_link is null)
        {
            CounterText.Text = "bağlı değil";
            return;
        }
        var c = _link.Counters;
        string last = c.LastFrameUtc is { } t ? $"{NodeCard.FormatDuration(DateTime.UtcNow - t)} önce" : "yok";
        CounterText.Text =
            $"{_link.Description}\n" +
            $"alınan çerçeve   {c.FramesReceived}\n" +
            $"gönderilen       {c.FramesSent}\n" +
            $"CRC hatası       {c.CrcErrors}\n" +
            $"atlanan bayt     {c.BytesSkipped}\n" +
            $"çözülemeyen      {c.DecodeErrors}\n" +
            $"son çerçeve      {last}";
    }

    private void RefreshChat()
    {
        // Entries are only added or updated; rebuilding ~hundreds of small borders is cheap enough.
        bool atBottom = ChatScroll.VerticalOffset >= ChatScroll.ScrollableHeight - 4;
        ChatPanel.Children.Clear();
        foreach (var e in _session.Chat) ChatPanel.Children.Add(ChatBubble(e));
        if (_session.Chat.Count != _chatCountShown && atBottom) ChatScroll.ScrollToEnd();
        _chatCountShown = _session.Chat.Count;
    }

    private static Border ChatBubble(ChatEntry e)
    {
        bool outgoing = e.Direction == ChatDirection.Outgoing;
        string time = e.TimeUtc.ToLocalTime().ToString("HH:mm:ss", Inv);
        string meta;
        Brush metaBrush = NodeCard.Muted;
        if (outgoing)
        {
            (string state, Brush brush) = e.State switch
            {
                null => ("gönderiliyor…", NodeCard.Muted),
                TxState.Queued => ("kuyrukta", NodeCard.Muted),
                TxState.SentDirect => (e.AckRequested ? "gönderildi, ACK bekleniyor" : "gönderildi (doğrudan)", NodeCard.Muted),
                TxState.SentViaRelay => (e.AckRequested ? "röle üzerinden gönderildi, ACK bekleniyor" : "röle üzerinden gönderildi", NodeCard.Warn),
                TxState.Acked => (e.ViaRelay ? "✓ ACK alındı (röle üzerinden)" : "✓ ACK alındı", NodeCard.Good),
                TxState.Failed => ("✗ gönderilemedi", NodeCard.Bad),
                _ => (e.State.ToString()!, NodeCard.Muted),
            };
            meta = $"#{e.MessageId} → {GcsSession.DisplayName(e.To)} · {time} · {state}" + (e.Retries > 0 ? $" · {e.Retries} tekrar" : "");
            metaBrush = brush;
        }
        else
        {
            meta = $"{GcsSession.DisplayName(e.From)} · #{e.MessageId} · {time} · {e.RssiDbm:F1} dBm / {e.SnrDb:F1} dB" + (e.ViaRelay ? " · röle üzerinden" : "");
        }

        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = e.Text, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 });
        body.Children.Add(new TextBlock { Text = meta, TextWrapping = TextWrapping.Wrap, FontSize = 10.5, Foreground = metaBrush, Margin = new Thickness(0, 3, 0, 0) });
        return new Border
        {
            Child = body,
            Background = outgoing ? NodeCard.Brush("#1E3A5F") : NodeCard.Brush("#313A46"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 6, 9, 6),
            Margin = outgoing ? new Thickness(40, 3, 0, 3) : new Thickness(0, 3, 40, 3),
            HorizontalAlignment = outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
    }

    private void RefreshAlerts()
    {
        var active = _session.ActiveAlerts;
        AlertPanel.Children.Clear();
        foreach (var a in active)
        {
            bool critical = a.Level == AlertLevel.Critical;
            AlertPanel.Children.Add(new Border
            {
                Background = NodeCard.Brush(critical ? "#3B1F23" : "#3A3016"),
                BorderBrush = critical ? NodeCard.Bad : NodeCard.Warn,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 8, 4),
                Child = new TextBlock
                {
                    Text = $"{(critical ? "⛔" : "⚠")}  {a.Text}",
                    Foreground = critical ? NodeCard.Bad : NodeCard.Warn,
                    FontWeight = FontWeights.SemiBold,
                },
            });
        }
        AlertStrip.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AlertStrip.Background = active.Any(a => a.Level == AlertLevel.Critical) ? NodeCard.Brush("#2A171B") : NodeCard.Brush("#26221A");
    }

    private void RefreshLinks(DateTime now)
    {
        LinkRows.Children.Clear();
        if (_session.Links is not { } table || table.Links.Count == 0)
        {
            LinkRows.Children.Add(new TextBlock { Text = "henüz link tablosu gelmedi", Foreground = NodeCard.Muted });
        }
        else
        {
            foreach (var l in table.Links)
            {
                var (state, brush) = l.State switch
                {
                    LinkState.Ok => ("iyi", NodeCard.Good),
                    LinkState.Weak => ("zayıf", NodeCard.Warn),
                    _ => ("kopuk", NodeCard.Bad),
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
                row.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = brush, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock
                {
                    FontFamily = new FontFamily("Consolas"),
                    Text = $"{GcsSession.LinkName(l.From, l.To),-7} {l.RssiDbm,7:F1} dBm  SNR {l.SnrDb,5:F1}  PDR {l.PdrPct,3} %  {state}",
                });
                LinkRows.Children.Add(row);
            }
        }
        if (_session.Role == GcsRole.Command) _charts.Update(_session, now);
    }

    private void RefreshConfig()
    {
        if (_session.RadioConfig is not { } c)
        {
            ConfigText.Text = "Node A'dan ayar bilgisi gelmedi.";
            return;
        }
        ConfigText.Text = $"Node A'da uygulanan: {c.FrequencyKhz / 1000.0:F1} MHz, {c.BandwidthKhz} kHz, SF{c.SpreadingFactor}, " +
                          $"CR 4/{c.CodingRateDenominator}, {c.TxPowerDbm} dBm, düşük pil {c.LowBatteryMv / 1000.0:F2} V";
    }

    private void AddEvent(GcsAlert a)
    {
        var item = new ListBoxItem
        {
            Content = new TextBlock { Text = $"{a.TimeUtc.ToLocalTime():HH:mm:ss}  {a.Text}", TextWrapping = TextWrapping.Wrap },
            Foreground = a.Level switch { AlertLevel.Critical => NodeCard.Bad, AlertLevel.Warning => NodeCard.Warn, _ => NodeCard.Fg },
        };
        EventList.Items.Insert(0, item);
        while (EventList.Items.Count > 200) EventList.Items.RemoveAt(EventList.Items.Count - 1);
        // Messages about the operator's input are not conditions of the system; they only go in the log.
        if (a.Key is "address" or "message" or "config" or "decode" or "connect") _log.Alert(a);
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo { FileName = _log.Folder, UseShellExecute = true });

    // ------------------------------------------------------------------ command line

    private static string[] Args => Environment.GetCommandLineArgs();

    private static string? Arg(string name)
    {
        var args = Args;
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private async Task ApplyCommandLineAsync()
    {
        if (Arg("--connect") is { } address)
        {
            FillAddresses(address);
            await ConnectAsync(address);
        }
        if (Args.Contains("--sim")) StartSim();
        if (Args.Contains("--mission"))
        {
            await Task.Delay(1000);   // a first pong, so the paused simulation is known
            StartMission_Click(this, new RoutedEventArgs());
        }
        else if (Args.Contains("--plan")) await PlanAsync(sendWhenDone: false);
        if (Arg("--send") is { } text)
        {
            await Task.Delay(1500);
            await SendTextAsync(text);
        }
        if (Arg("--screenshot") is { } file)
        {
            double after = double.TryParse(Arg("--after"), NumberStyles.Float, Inv, out double a) ? a : 5;
            await Task.Delay(TimeSpan.FromSeconds(after));
            SaveScreenshot(file);
            Close();
        }
    }

    private void SaveScreenshot(string file)
    {
        var root = (FrameworkElement)Content;
        root.UpdateLayout();   // rows added since the last layout pass would render empty
        var dpi = VisualTreeHelper.GetDpi(this);
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using var fs = File.Create(file);
        enc.Save(fs);
    }
}
