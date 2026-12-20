using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RelaySim.Core.Math;
using RelaySim.Core.World;

namespace Gcs.App;

public enum MarkerKind { NodeA, NodeB, GroundRelay, Uav, Target, Accessible }

/// <summary>A point on the map. <see cref="Dim"/>: position only assumed (scene default).</summary>
public sealed record MapMarker(MarkerKind Kind, Vec3 Position, string Label, bool Dim = false, double HeadingDeg = 0);

/// <summary>A link line, coloured by margin (dB) when known, else by state.</summary>
public sealed record MapLink(Vec3 From, Vec3 To, double? MarginDb, Gcs.Core.Serial.LinkState? State = null, bool Planned = false);

/// <summary>
/// Offline vector map of the campus scene (FR5): SRTM terrain shading, building footprints from
/// the scene file, nodes, relay, UAV and links. North is up; wheel zooms at the cursor, left drag
/// pans, double click fits the campus. No tiles and no internet: everything comes from the scene.
/// </summary>
public sealed class CampusMap : FrameworkElement
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly Typeface Ui = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiBold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private CampusScene? _scene;
    private BitmapSource? _terrain;
    private Rect _terrainRect;
    private StreamGeometry? _buildings;
    private Rect _sceneBounds = Rect.Empty;
    private double _scale = 1;           // screen px per metre
    private Point _center;               // ENU (east, north) at the middle of the view
    private bool _fitted;
    private Point? _dragFrom;
    private Point _dragCenter;
    private Point? _cursor;
    private IReadOnlyList<MapMarker> _markers = [];
    private IReadOnlyList<MapLink> _links = [];
    private IReadOnlyList<Vec3> _trail = [];

    public CampusMap()
    {
        ClipToBounds = true;
        Focusable = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    public CampusScene? Scene
    {
        get => _scene;
        set
        {
            _scene = value;
            if (value is null) return;
            BuildTerrain(value);
            BuildBuildings(value);
            _fitted = false;
            Fit();
            InvalidateVisual();
        }
    }

    public void SetOverlay(IReadOnlyList<MapMarker> markers, IReadOnlyList<MapLink> links, IReadOnlyList<Vec3> trail)
    {
        _markers = markers;
        _links = links;
        _trail = trail;
        InvalidateVisual();
    }

    /// <summary>Shows the whole campus.</summary>
    public void Fit()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || _sceneBounds.IsEmpty) return;
        _scale = System.Math.Min(ActualWidth / _sceneBounds.Width, ActualHeight / _sceneBounds.Height) * 0.92;
        _center = new Point(_sceneBounds.X + _sceneBounds.Width / 2, _sceneBounds.Y + _sceneBounds.Height / 2);
        _fitted = true;
        InvalidateVisual();
    }

    // ------------------------------------------------------------------ scene geometry

    private void BuildTerrain(CampusScene scene)
    {
        var t = scene.Terrain;
        if (t.Heights is not { } h)
        {
            _terrain = null;
            return;
        }
        int rows = h.GetLength(0), cols = h.GetLength(1);
        double min = double.MaxValue, max = double.MinValue;
        foreach (double v in h) { min = System.Math.Min(min, v); max = System.Math.Max(max, v); }

        // Hillshade, light from the north-west, plus a slight tint by elevation.
        var px = new byte[rows * cols * 4];
        double az = 315 * System.Math.PI / 180, alt = 45 * System.Math.PI / 180;
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                double dzdx = (h[r, System.Math.Min(c + 1, cols - 1)] - h[r, System.Math.Max(c - 1, 0)]) / (2 * t.CellSize);
                double dzdy = (h[System.Math.Min(r + 1, rows - 1), c] - h[System.Math.Max(r - 1, 0), c]) / (2 * t.CellSize);
                double slope = System.Math.Atan(System.Math.Sqrt(dzdx * dzdx + dzdy * dzdy));
                double aspect = System.Math.Atan2(dzdy, -dzdx);
                double shade = System.Math.Cos(alt) * System.Math.Cos(slope) +
                               System.Math.Sin(alt) * System.Math.Sin(slope) * System.Math.Cos(az - aspect);
                shade = System.Math.Clamp(shade, 0, 1);
                double e = max > min ? (h[r, c] - min) / (max - min) : 0.5;
                double k = 0.35 + 0.95 * shade;
                // Image row 0 is the southern grid row: the map transform flips Y.
                int i = (r * cols + c) * 4;
                px[i + 0] = Byte((30 + 14 * e) * k);   // B
                px[i + 1] = Byte((46 + 22 * e) * k);   // G
                px[i + 2] = Byte((40 + 34 * e) * k);   // R
                px[i + 3] = 255;
            }
        var bmp = BitmapSource.Create(cols, rows, 96, 96, PixelFormats.Bgra32, null, px, cols * 4);
        bmp.Freeze();
        _terrain = bmp;
        _terrainRect = new Rect(t.OriginEast - t.CellSize / 2, t.OriginNorth - t.CellSize / 2, cols * t.CellSize, rows * t.CellSize);
    }

    private static byte Byte(double v) => (byte)System.Math.Clamp(v, 0, 255);

    private void BuildBuildings(CampusScene scene)
    {
        var g = new StreamGeometry();
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        using (var ctx = g.Open())
            foreach (var b in scene.Buildings)
            {
                var c = b.FootprintCorners;
                ctx.BeginFigure(new Point(c[0].X, c[0].Y), true, true);
                for (int i = 1; i < c.Length; i++) ctx.LineTo(new Point(c[i].X, c[i].Y), true, false);
                foreach (var p in c)
                {
                    minX = System.Math.Min(minX, p.X); maxX = System.Math.Max(maxX, p.X);
                    minY = System.Math.Min(minY, p.Y); maxY = System.Math.Max(maxY, p.Y);
                }
            }
        _buildings = g;
        // Start view: the two nodes and the campus core between them (far OSM buildings stay off screen).
        var na = scene.NodeA; var nb = scene.NodeB;
        double pad = System.Math.Max(120, 0.2 * System.Math.Sqrt((na.X - nb.X) * (na.X - nb.X) + (na.Y - nb.Y) * (na.Y - nb.Y)));
        _sceneBounds = new Rect(System.Math.Min(na.X, nb.X) - pad, System.Math.Min(na.Y, nb.Y) - pad,
                                System.Math.Abs(na.X - nb.X) + 2 * pad, System.Math.Abs(na.Y - nb.Y) + 2 * pad);
        if (minX >= maxX) _sceneBounds = new Rect(-300, -300, 600, 600);
    }

    // ------------------------------------------------------------------ transform

    private Matrix WorldToScreen =>
        new(_scale, 0, 0, -_scale, ActualWidth / 2 - _scale * _center.X, ActualHeight / 2 + _scale * _center.Y);

    private Point ToScreen(Vec3 p) => ToScreen(p.X, p.Y);
    private Point ToScreen(double e, double n) => WorldToScreen.Transform(new Point(e, n));

    private Point ToWorld(Point screen)
    {
        var m = WorldToScreen;
        m.Invert();
        return m.Transform(screen);
    }

    // ------------------------------------------------------------------ input

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (!_fitted) Fit();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var at = e.GetPosition(this);
        var before = ToWorld(at);
        _scale = System.Math.Clamp(_scale * (e.Delta > 0 ? 1.2 : 1 / 1.2), 0.05, 40);
        var after = ToWorld(at);
        _center = new Point(_center.X + before.X - after.X, _center.Y + before.Y - after.Y);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Fit();
            return;
        }
        _dragFrom = e.GetPosition(this);
        _dragCenter = _center;
        CaptureMouse();
        Focus();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        _cursor = p;
        if (_dragFrom is { } from)
        {
            _center = new Point(_dragCenter.X - (p.X - from.X) / _scale, _dragCenter.Y + (p.Y - from.Y) / _scale);
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _dragFrom = null;
        ReleaseMouseCapture();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _cursor = null;
        InvalidateVisual();
    }

    // ------------------------------------------------------------------ drawing

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(NodeCard.Brush("#141820"), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_scene is null) return;

        var m = WorldToScreen;
        if (_terrain is not null)
        {
            dc.PushTransform(new MatrixTransform(m));
            dc.DrawImage(_terrain, _terrainRect);
            dc.Pop();
        }
        if (_buildings is not null)
        {
            var g = _buildings.Clone();
            g.Transform = new MatrixTransform(m);
            dc.DrawGeometry(NodeCard.Brush("#59626F"), new Pen(NodeCard.Brush("#8E98A8"), 0.8), g);
        }
        if (_scale >= 0.8) DrawBuildingNames(dc);

        if (_trail.Count > 1)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(ToScreen(_trail[0]), false, false);
                for (int i = 1; i < _trail.Count; i++) ctx.LineTo(ToScreen(_trail[i]), true, false);
            }
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)), 1.2), g);
        }

        foreach (var l in _links) DrawLink(dc, l);
        foreach (var mk in _markers.OrderBy(x => x.Kind == MarkerKind.Uav)) DrawMarker(dc, mk);

        DrawScaleBar(dc);
        DrawNorthArrow(dc);
        DrawCursorInfo(dc);
    }

    private void DrawBuildingNames(DrawingContext dc)
    {
        var brush = new SolidColorBrush(Color.FromArgb(200, 0xDC, 0xE2, 0xEA));
        foreach (var b in _scene!.Buildings)
        {
            if (b.Name.StartsWith("İsimsiz", StringComparison.Ordinal) || b.Name == "building") continue;
            string name = b.Name.Replace("Çankaya Üniversitesi ", "");
            var ft = Text(name, 10, brush);
            if (ft.Width > System.Math.Max(b.Size.X, b.Size.Y) * _scale * 1.4) continue;   // does not fit
            var c = ToScreen(b.Center);
            dc.DrawText(ft, new Point(c.X - ft.Width / 2, c.Y - ft.Height / 2));
        }
    }

    private void DrawLink(DrawingContext dc, MapLink l)
    {
        Brush brush = l.MarginDb is { } mdb
            ? mdb >= 10 ? NodeCard.Good : mdb >= 0 ? NodeCard.Warn : NodeCard.Bad
            : l.State switch
            {
                Gcs.Core.Serial.LinkState.Ok => NodeCard.Good,
                Gcs.Core.Serial.LinkState.Weak => NodeCard.Warn,
                Gcs.Core.Serial.LinkState.Down => NodeCard.Bad,
                _ => NodeCard.Muted,
            };
        if (l.Planned) brush = NodeCard.Brush("#C084FC");
        var pen = new Pen(brush, l.Planned ? 1.5 : 3) { DashStyle = l.Planned ? DashStyles.Dash : DashStyles.Solid };
        var a = ToScreen(l.From);
        var b = ToScreen(l.To);
        if (!l.Planned) dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), 6), a, b);
        dc.DrawLine(pen, a, b);
        if (l.MarginDb is { } margin && !l.Planned)
        {
            var mid = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            var ft = Text(FormattableString.Invariant($"{margin:F0} dB"), 10.5, brush, bold: true);
            var box = new Rect(mid.X - ft.Width / 2 - 4, mid.Y - ft.Height / 2 - 1, ft.Width + 8, ft.Height + 2);
            dc.DrawRoundedRectangle(NodeCard.Brush("#E01D222A"), null, box, 3, 3);
            dc.DrawText(ft, new Point(box.X + 4, box.Y + 1));
        }
    }

    private void DrawMarker(DrawingContext dc, MapMarker mk)
    {
        var p = ToScreen(mk.Position);
        if (mk.Dim) dc.PushOpacity(0.5);
        switch (mk.Kind)
        {
            case MarkerKind.NodeA or MarkerKind.NodeB:
            {
                var fill = NodeCard.Brush(mk.Kind == MarkerKind.NodeA ? "#3B82F6" : "#F97316");
                dc.DrawEllipse(fill, new Pen(Brushes.White, 1.5), p, 10, 10);
                var ft = Text(mk.Kind == MarkerKind.NodeA ? "A" : "B", 11, Brushes.White, bold: true);
                dc.DrawText(ft, new Point(p.X - ft.Width / 2, p.Y - ft.Height / 2));
                break;
            }
            case MarkerKind.GroundRelay:
            {
                dc.DrawEllipse(NodeCard.Brush("#A855F7"), new Pen(Brushes.White, 1.2), p, 8, 8);
                var ft = Text("R", 10, Brushes.White, bold: true);
                dc.DrawText(ft, new Point(p.X - ft.Width / 2, p.Y - ft.Height / 2));
                break;
            }
            case MarkerKind.Target:
            {
                var g = Polygon(p, [(0, -11), (11, 0), (0, 11), (-11, 0)]);
                dc.DrawGeometry(NodeCard.Brush("#40A855F7"), new Pen(NodeCard.Brush("#C084FC"), 2), g);
                dc.DrawEllipse(NodeCard.Brush("#C084FC"), null, p, 2.5, 2.5);
                break;
            }
            case MarkerKind.Accessible:
            {
                var g = Polygon(p, [(-7, -7), (7, -7), (7, 7), (-7, 7)]);
                dc.DrawGeometry(NodeCard.Brush("#40FBBF24"), new Pen(NodeCard.Warn, 1.8), g);
                break;
            }
            case MarkerKind.Uav:
            {
                double a = mk.HeadingDeg * System.Math.PI / 180;
                (double X, double Y) R(double x, double y) =>
                    (x * System.Math.Cos(a) - y * System.Math.Sin(a), x * System.Math.Sin(a) + y * System.Math.Cos(a));
                var g = Polygon(p, [R(0, -12), R(8, 9), R(0, 5), R(-8, 9)]);
                dc.DrawGeometry(Brushes.White, new Pen(NodeCard.Brush("#1D222A"), 1.5), g);
                break;
            }
        }
        if (mk.Label.Length > 0)
        {
            var ft = Text(mk.Label, 11, NodeCard.Fg);
            var at = new Point(p.X + 13, p.Y - ft.Height / 2);
            dc.DrawRoundedRectangle(NodeCard.Brush("#C81D222A"), null, new Rect(at.X - 3, at.Y - 1, ft.Width + 6, ft.Height + 2), 3, 3);
            dc.DrawText(ft, at);
        }
        if (mk.Dim) dc.Pop();
    }

    private static StreamGeometry Polygon(Point c, (double X, double Y)[] pts)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(c.X + pts[0].X, c.Y + pts[0].Y), true, true);
            foreach (var q in pts.Skip(1)) ctx.LineTo(new Point(c.X + q.X, c.Y + q.Y), true, false);
        }
        return g;
    }

    private void DrawScaleBar(DrawingContext dc)
    {
        double[] steps = [5, 10, 20, 50, 100, 200, 500, 1000];
        double metres = steps.LastOrDefault(s => s * _scale <= 140, steps[0]);
        double w = metres * _scale;
        var at = new Point(16, ActualHeight - 22);
        var pen = new Pen(NodeCard.Fg, 2);
        dc.DrawLine(pen, at, new Point(at.X + w, at.Y));
        dc.DrawLine(pen, new Point(at.X, at.Y - 5), new Point(at.X, at.Y + 1));
        dc.DrawLine(pen, new Point(at.X + w, at.Y - 5), new Point(at.X + w, at.Y + 1));
        var ft = Text(metres >= 1000 ? $"{metres / 1000:0} km" : $"{metres:0} m", 11, NodeCard.Fg);
        dc.DrawText(ft, new Point(at.X + w / 2 - ft.Width / 2, at.Y - 19));
    }

    private void DrawNorthArrow(DrawingContext dc)
    {
        var c = new Point(ActualWidth - 30, 34);
        var g = Polygon(c, [(0, -15), (8, 9), (0, 4), (-8, 9)]);
        dc.DrawGeometry(NodeCard.Fg, null, g);
        var ft = Text("K", 11, NodeCard.Fg, bold: true);
        dc.DrawText(ft, new Point(c.X - ft.Width / 2, c.Y + 11));
    }

    private void DrawCursorInfo(DrawingContext dc)
    {
        if (_cursor is not { } cur || _scene is null) return;
        var w = ToWorld(cur);
        var (lat, lon, _) = _scene.Geo.ToGeo(new Vec3(w.X, w.Y, 0));
        double ground = _scene.Terrain.HeightAt(w.X, w.Y) + _scene.Geo.OriginAlt;
        var ft = Text(FormattableString.Invariant($"E {w.X:F0}  N {w.Y:F0} m   ·   {lat:F5}, {lon:F5}   ·   zemin {ground:F0} m"), 11, NodeCard.Fg);
        var box = new Rect(ActualWidth - ft.Width - 24, ActualHeight - ft.Height - 16, ft.Width + 12, ft.Height + 6);
        dc.DrawRoundedRectangle(NodeCard.Brush("#D91D222A"), null, box, 4, 4);
        dc.DrawText(ft, new Point(box.X + 6, box.Y + 3));
    }

    private FormattedText Text(string s, double size, Brush brush, bool bold = false) =>
        new(s, Inv, FlowDirection.LeftToRight, bold ? UiBold : Ui, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
