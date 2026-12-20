using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Gcs.Core.Session;

namespace Gcs.App;

/// <summary>Health card of one node: battery, buffer, airtime, signal, GPS and last-seen age (SRS FR3).</summary>
public sealed class NodeCard
{
    /// <summary>Telemetry comes every 5 s; after this the node counts as stale.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(15);

    private readonly Ellipse _dot = new() { Width = 9, Height = 9, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _age = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _battery = new() { FontFamily = new FontFamily("Consolas"), FontSize = 15, FontWeight = FontWeights.SemiBold };
    private readonly ColumnDefinition _barFill = new(), _barRest = new();
    private readonly Border _barFillBorder = new() { CornerRadius = new CornerRadius(3) };
    private readonly Dictionary<string, TextBlock> _values = new();

    public NodeCard(string name)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(_age, Dock.Right);
        header.Children.Add(_age);
        header.Children.Add(_dot);
        header.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, FontSize = 13 });

        var bar = new Grid { Height = 6, Margin = new Thickness(0, 4, 0, 8) };
        bar.ColumnDefinitions.Add(_barFill);
        bar.ColumnDefinitions.Add(_barRest);
        bar.Children.Add(new Border { Background = Brush("#323A46"), CornerRadius = new CornerRadius(3) });
        Grid.SetColumnSpan(bar.Children[0], 2);
        bar.Children.Add(_barFillBorder);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        string[] keys = ["Tampon", "Yayın süresi", "RSSI / SNR", "Çalışma", "GPS", "Hata"];
        for (int i = 0; i < keys.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition());
            var k = new TextBlock { Text = keys[i], Foreground = Muted, Margin = new Thickness(0, 1, 8, 1) };
            var v = new TextBlock { FontFamily = new FontFamily("Consolas"), Margin = new Thickness(0, 1, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetRow(k, i);
            Grid.SetRow(v, i);
            Grid.SetColumn(v, 1);
            grid.Children.Add(k);
            grid.Children.Add(v);
            _values[keys[i]] = v;
        }

        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(_battery);
        body.Children.Add(bar);
        body.Children.Add(grid);
        Root = new Border
        {
            Background = Brush("#272E38"), BorderBrush = Brush("#323A46"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 8),
            Child = body,
        };
        Update(null, DateTime.UtcNow);
    }

    public Border Root { get; }

    public void Update(NodeStatus? node, DateTime nowUtc)
    {
        var t = node?.Last;
        if (t is null || node!.LastSeenUtc is not { } seen)
        {
            _dot.Fill = Brush("#4A5464");
            _age.Text = "veri yok";
            _age.Foreground = Muted;
            _battery.Text = "-- V";
            SetBar(0, Muted);
            foreach (var v in _values.Values) v.Text = "-";
            return;
        }

        var age = nowUtc - seen;
        bool stale = age > StaleAfter;
        _dot.Fill = stale ? Bad : Good;
        _age.Text = age.TotalSeconds < 1.5 ? "şimdi" : $"{FormatDuration(age)} önce";
        _age.Foreground = stale ? Bad : Muted;

        _battery.Text = $"{t.BatteryV:F2} V  ·  %{t.StateOfChargePct}";
        var barBrush = node.LowBattery ? Bad : t.StateOfChargePct < 30 ? Warn : Good;
        _battery.Foreground = node.LowBattery ? Bad : Fg;
        SetBar(t.StateOfChargePct / 100.0, barBrush);

        _values["Tampon"].Text = $"{t.BufferUsed}/{t.BufferCapacity} paket";
        _values["Tampon"].Foreground = t.BufferUsed >= t.BufferCapacity ? Bad : Fg;
        _values["Yayın süresi"].Text = $"%{t.AirtimePermille / 10.0:F1}  (sınır %1)";
        _values["Yayın süresi"].Foreground = t.AirtimePermille > 10 ? Warn : Fg;
        _values["RSSI / SNR"].Text = $"{t.RssiDbm:F1} dBm / {t.SnrDb:F1} dB";
        _values["Çalışma"].Text = FormatDuration(TimeSpan.FromSeconds(t.UptimeS));
        _values["GPS"].Text = t.GpsFix ? $"{t.Latitude:F5}, {t.Longitude:F5}  {t.AltitudeM:F0} m" : "konum yok";
        _values["GPS"].Foreground = t.GpsFix ? Fg : Warn;
        _values["Hata"].Text = $"CRC {t.CrcErrors} · gönderim {t.TxFailures}";
    }

    private void SetBar(double fraction, Brush brush)
    {
        fraction = System.Math.Clamp(fraction, 0, 1);
        _barFill.Width = new GridLength(fraction, GridUnitType.Star);
        _barRest.Width = new GridLength(1 - fraction, GridUnitType.Star);
        _barFillBorder.Background = brush;
    }

    public static string FormatDuration(TimeSpan d) =>
        d.TotalSeconds < 60 ? $"{d.TotalSeconds:F0} s"
        : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes} dk {d.Seconds} s"
        : $"{(int)d.TotalHours} sa {d.Minutes} dk";

    internal static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    internal static readonly SolidColorBrush Fg = Brush("#DCE2EA");
    internal static readonly SolidColorBrush Muted = Brush("#8B95A5");
    internal static readonly SolidColorBrush Good = Brush("#4ADE80");
    internal static readonly SolidColorBrush Warn = Brush("#FBBF24");
    internal static readonly SolidColorBrush Bad = Brush("#F87171");
}
