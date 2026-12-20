using Gcs.Core.Serial;
using Gcs.Core.Session;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;

namespace Gcs.App;

/// <summary>RSSI and PDR of the three links from Node A's link tables, last <see cref="WindowSeconds"/> s.</summary>
public sealed class LinkCharts
{
    public const double WindowSeconds = 300;

    private static readonly (byte From, byte To, string Name, OxyColor Color)[] Links =
    [
        (NodeId.NodeA, NodeId.NodeB, "A–B", OxyColor.FromRgb(248, 113, 113)),
        (NodeId.NodeA, NodeId.Relay, "A–Röle", OxyColor.FromRgb(96, 165, 250)),
        (NodeId.Relay, NodeId.NodeB, "Röle–B", OxyColor.FromRgb(74, 222, 128)),
    ];

    private static readonly OxyColor Fg = OxyColor.FromRgb(0xDC, 0xE2, 0xEA);
    private static readonly OxyColor Muted = OxyColor.FromRgb(0x8B, 0x95, 0xA5);
    private static readonly OxyColor GridColor = OxyColor.FromRgb(0x2E, 0x35, 0x40);
    private static readonly OxyColor AxisLine = OxyColor.FromRgb(0x46, 0x50, 0x5E);

    private readonly LineSeries[] _rssi, _pdr;

    public LinkCharts()
    {
        Rssi = MakeModel("RSSI", "dBm");
        Pdr = MakeModel("PDR", "%");
        Pdr.Axes[1].Minimum = -5;
        Pdr.Axes[1].Maximum = 105;
        _rssi = Links.Select(l => Add(Rssi, l.Name, l.Color)).ToArray();
        _pdr = Links.Select(l => Add(Pdr, l.Name, l.Color)).ToArray();
    }

    public PlotModel Rssi { get; }
    public PlotModel Pdr { get; }

    public void Update(GcsSession session, DateTime nowUtc)
    {
        double now = session.SecondsSinceStart(nowUtc);
        double from = now - WindowSeconds;
        double lo = -130, hi = -80;
        for (int i = 0; i < Links.Length; i++)
        {
            _rssi[i].Points.Clear();
            _pdr[i].Points.Clear();
            if (!session.LinkHistory.TryGetValue((Links[i].From, Links[i].To), out var samples)) continue;
            foreach (var s in samples)
            {
                if (s.T < from) continue;
                _rssi[i].Points.Add(new DataPoint(s.T, s.RssiDbm));
                _pdr[i].Points.Add(new DataPoint(s.T, s.PdrPct));
                lo = System.Math.Min(lo, s.RssiDbm);
                hi = System.Math.Max(hi, s.RssiDbm);
            }
        }

        foreach (var m in new[] { Rssi, Pdr })
        {
            m.Axes[0].Minimum = System.Math.Max(0, from);
            m.Axes[0].Maximum = System.Math.Max(30, now);
        }
        Rssi.Axes[1].Minimum = System.Math.Floor((lo - 5) / 10) * 10;
        Rssi.Axes[1].Maximum = System.Math.Ceiling((hi + 5) / 10) * 10;
        Rssi.InvalidatePlot(true);
        Pdr.InvalidatePlot(true);
    }

    private static PlotModel MakeModel(string title, string unit)
    {
        var m = new PlotModel
        {
            Title = title, TitleFontSize = 11.5, TitleFontWeight = OxyPlot.FontWeights.Bold, TitleColor = Fg, TextColor = Muted,
            PlotAreaBorderColor = AxisLine, PlotAreaBorderThickness = new OxyThickness(1, 0, 0, 1),
            Background = OxyColors.Transparent, PlotMargins = new OxyThickness(44, 4, 10, 32),
        };
        foreach (var pos in new[] { AxisPosition.Bottom, AxisPosition.Left })
            m.Axes.Add(new LinearAxis
            {
                Position = pos, Title = pos == AxisPosition.Bottom ? "t (s)" : unit, FontSize = 10,
                MajorGridlineStyle = LineStyle.Solid, MajorGridlineColor = GridColor, TicklineColor = AxisLine, AxislineColor = AxisLine,
                TextColor = Muted, TitleColor = Muted,
            });
        m.Legends.Add(new Legend
        {
            LegendPosition = LegendPosition.BottomRight, LegendFontSize = 9, LegendTextColor = Fg,
            LegendBackground = OxyColor.FromAColor(200, OxyColor.FromRgb(0x1D, 0x22, 0x2A)), LegendBorder = AxisLine,
        });
        return m;
    }

    private static LineSeries Add(PlotModel m, string title, OxyColor c)
    {
        var s = new LineSeries { Title = title, Color = c, StrokeThickness = 1.4 };
        m.Series.Add(s);
        return s;
    }
}
