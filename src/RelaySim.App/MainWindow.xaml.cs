using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using RelaySim.App.Rendering;
using RelaySim.Core.Math;
using RelaySim.Core.Rf;
using RelaySim.Core.Sim;
using RelaySim.Core.World;

namespace RelaySim.App;

public partial class MainWindow : Window
{
    private readonly SimConfig _config;
    private readonly CampusScene _scene;
    private readonly SimulationEngine _engine;
    private readonly SimUdpBridge? _bridge;
    private readonly SceneRenderer _renderer;
    private readonly LiveCharts _charts = new();
    private readonly Dictionary<string, TextBlock> _status = new();
    private readonly TextBlock[] _channelRows = new TextBlock[3];

    private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();
    private int _frames;
    private double _fps;
    private double _lastChartTime = -1, _lastChartInvalidate, _lastTrailTime = -1;
    private double _lastSimTime = -1;
    private CameraRig? _rig;
    private readonly PoseInterpolator _pose = new();
    private (char Node, bool Destination)? _pick;   // waiting for a ground click: start position or destination of A/B
    private char? _dragNode;                        // operator is dragging a destination arrow from this vehicle
    private Vec3 _drawnA, _drawnB;                  // vehicle positions as drawn this frame
    private double? _shownPlanTime;
    private MiniMap? _mini;
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();
    private double _lastFrameTime;

    private static readonly Brush FgBrush = (Brush)Application.Current.FindResource("Fg");
    private static readonly Brush MutedBrush = (Brush)Application.Current.FindResource("Muted");
    private static readonly Brush GoodBrush = (Brush)Application.Current.FindResource("Good");
    private static readonly Brush BadBrush = (Brush)Application.Current.FindResource("Bad");
    private static readonly Brush WarnBrush = (Brush)Application.Current.FindResource("Warn");

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public MainWindow()
    {
        InitializeComponent();

        _config = SimConfig.Load(RepoPaths.Config);
        // Scene: "--scene path.json" or a bare *.json argument; otherwise the default campus.
        var cli = Environment.GetCommandLineArgs().Skip(1).ToArray();
        string scenePath = cli.SkipWhile(a => a != "--scene").Skip(1).FirstOrDefault()
                           ?? cli.FirstOrDefault(a => a.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && File.Exists(a))
                           ?? RepoPaths.DefaultScene;
        _scene = SceneLoader.Load(scenePath);
        _engine = new SimulationEngine(_config, _scene, Path.GetDirectoryName(RepoPaths.Config));
        SceneText.Text = $"{_scene.Name} · {_scene.Buildings.Count} bina · LoRa SF{_config.Rf.SpreadingFactor}, " +
                         $"{_config.Rf.TxPowerDbm:F0} dBm · Fizik {_config.Timing.PhysicsHz:F0} Hz (RK4) · 1× gerçek zaman";

        _engine.EventRaised += e => Dispatcher.BeginInvoke(() => AddEvent($"{e.SimTime,6:F1}s {e.Kind}: {e.Message}"));
        try
        {
            _bridge = new SimUdpBridge(_engine);
            _bridge.Log += msg => Dispatcher.BeginInvoke(() => AddEvent(msg));
            AddEvent($"UDP: dinleniyor {_config.Udp.ListenPort}, GCS → {_config.Udp.GcsHost}:{_config.Udp.GcsPort}");
        }
        catch (SocketException ex)
        {
            AddEvent($"UDP başlatılamadı ({ex.Message}). Port {_config.Udp.ListenPort} kullanımda olabilir.");
        }

        _renderer = new SceneRenderer(Viewport);
        _renderer.Build(_scene);
        _rig = new CameraRig(Viewport, _scene) { FramePoints = FramePoints };
        _mini = new MiniMap(MiniMap, _scene);
        Viewport.PreviewMouseWheel += Viewport_PreviewMouseWheel;
        Viewport.PreviewMouseLeftButtonDown += Viewport_PreviewMouseLeftButtonDown;
        Viewport.PreviewMouseMove += Viewport_PreviewMouseMove;
        Viewport.PreviewMouseLeftButtonUp += Viewport_PreviewMouseLeftButtonUp;
        SetNodeBoxes(_scene.NodeA, _scene.NodeB);
        _drawnA = _scene.NodeA; _drawnB = _scene.NodeB;
        AutoPlanCheck.IsChecked = _config.Mission.AutoRelayPlanning;
        VehicleSpeed.Value = _config.Mission.VehicleSpeedMps;
        VehicleSpeedText.Text = $"{VehicleSpeed.Value:F1} m/s";
        PreviewKeyDown += Window_PreviewKeyDown;

        // Threshold lines: sensitivity (margin 0), launch margin and return margin as RSSI levels.
        double sensitivity = _config.Rf.NoiseFloorDbm + _config.Rf.SnrLimitDb;
        var ms0 = _config.Mission;
        _charts.SetThresholds(sensitivity, sensitivity + ms0.LaunchMarginDb, sensitivity + ms0.ReturnMarginDb);
        ThrReturn.Text = $"- - {(sensitivity + ms0.ReturnMarginDb).ToString("F1", Inv)} dBm";
        ThrReturnNote.Text = $"dönüş · marj {ms0.ReturnMarginDb:F0} dB (yalnız A↔B)";
        ThrLaunch.Text = $"- - {(sensitivity + ms0.LaunchMarginDb).ToString("F1", Inv)} dBm";
        ThrLaunchNote.Text = $"kalkış / zayıf · marj {ms0.LaunchMarginDb:F0} dB";
        ThrLost.Text = $"- - {sensitivity.ToString("F1", Inv)} dBm";
        ThrHint.Text = $"Kesikli çizgiler grafiklerde bu seviyeleri gösterir. Kalkış ve dönüş kararı {ms0.MarginAverageS:F0} s ortalamaya göre verilir.";
        RssiAbPlot.Model = _charts.Ab;
        RssiArPlot.Model = _charts.Ar;
        RssiRbPlot.Model = _charts.Rb;
        RssiRelayPlot.Model = _charts.Relay;
        RssiAllPlot.Model = _charts.All;

        BuildStatusRows();
        for (int i = 0; i < 3; i++)
        {
            _channelRows[i] = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 11, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 1, 0, 2) };
            ChannelPanel.Children.Add(_channelRows[i]);
        }

        WindSpeed.Value = _config.Wind.MeanSpeed;
        WindDir.Value = _config.Wind.DirectionFromDeg;
        WindGust.Value = _config.Wind.GustSigma;
        UpdateWindLabels();

        if (_scene.DefaultTarget is { } dt) SetTargetBoxes(dt);
        _engine.Reset(Scenario.FullFlight, _scene.DefaultTarget);
        _engine.StartThread();
        SetView(ViewMode.Orbit);

        CompositionTarget.Rendering += OnRendering;
        HandleAutomationArgs();
        Closed += (_, _) =>
        {
            CompositionTarget.Rendering -= OnRendering;
            _engine.Dispose();   // stop the physics thread first: it publishes through the bridge
            _bridge?.Dispose();
        };
    }

    /// <summary>
    /// Demo/verification flags: --plan (run FR4 and use its target), --autostart, --no-auto-plan
    /// (built-in FR4 off: the target comes from the GCS over UDP),
    /// --view orbit|top|chase, --screenshot file.png --after seconds (saves the window and closes the app).
    /// </summary>
    private void HandleAutomationArgs()
    {
        var args = Environment.GetCommandLineArgs();
        string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();

        if (args.Contains("--no-auto-plan"))
        {
            AutoPlanCheck.IsChecked = false;
            _engine.SetAutoRelayPlanning(false);
        }
        if (args.Contains("--plan"))
        {
            Plan_Click(this, new RoutedEventArgs());
            if (ReadTarget() is { } t) _engine.Reset(SelectedScenario, t);
        }
        if (args.Contains("--autostart")) _engine.Start();
        if (Arg("--nodes") is { } nodes) // "aE,aN,bE,bN"
        {
            var v = nodes.Split(',').Select(x => double.Parse(x, Inv)).ToArray();
            SetNodeBoxes(new Vec3(v[0], v[1], 0), new Vec3(v[2], v[3], 0));
            ApplyNodes_Click(this, new RoutedEventArgs());
        }
        if (Arg("--speed") is { } speed) VehicleSpeed.Value = double.Parse(speed, Inv);
        if (Arg("--dest") is { } dest) // "aE,aN,bE,bN"; "-" leaves a vehicle where it is
        {
            var v = dest.Split(',');
            DestAE.Text = v[0] == "-" ? "" : v[0]; DestAN.Text = v[0] == "-" ? "" : v[1];
            DestBE.Text = v[2] == "-" ? "" : v[2]; DestBN.Text = v[2] == "-" ? "" : v[3];
            SendDestinations_Click(this, new RoutedEventArgs());
        }
        switch (Arg("--view"))
        {
            case "top": ViewTop.IsChecked = true; break;
            case "chase": ViewChase.IsChecked = true; break;
        }

        if (Arg("--drag") is { } drag) // "B,E,N[,drop]": press on vehicle B, drag to (E,N) on screen; "drop" releases there
        {
            var v = drag.Split(',');
            var to = new Vec3(double.Parse(v[1], Inv), double.Parse(v[2], Inv), 0);
            var t1 = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            t1.Tick += (_, _) =>
            {
                t1.Stop();
                var node = v[0][0] == 'A' ? _drawnA : _drawnB;
                bool grabbed = BeginDragAt(ScreenOf(node) + new Vector(8, 5)); // slightly off the vehicle centre
                AddEvent($"drag test: grabbed={grabbed} node={_dragNode}");
                DragTo(ScreenOf(to));
                if (v.Length > 3 && v[3] == "drop") DropAt(ScreenOf(to));
            };
            t1.Start();
        }

        if (Arg("--screenshot") is { } file)
        {
            double after = double.TryParse(Arg("--after"), NumberStyles.Float, Inv, out double a) ? a : 5;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(after) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                SaveScreenshot(file);
                AddEvent($"FPS at screenshot: {_fps:F0}");
                File.WriteAllText(Path.ChangeExtension(file, ".txt"),
                    $"fps={_fps.ToString("F1", Inv)}\n" + string.Join("\n", _status.Select(kv => $"{kv.Key}={kv.Value.Text}")) + "\n" +
                    string.Join("\n", _channelRows.Select(r => r.Text)) + "\n" + PlanText.Text + "\n");
                Close();
            };
            timer.Start();
        }
    }

    private void SaveScreenshot(string file)
    {
        var root = (FrameworkElement)Content;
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

    // ------------------------------------------------------------------ status panel

    private void BuildStatusRows()
    {
        string[] keys =
        [
            "Görev", "A↔B ort. marj", "Node A", "Node B", "Sim zamanı", "Gerçek zaman oranı", "Konum (E,N,U)", "Hız", "Roll/Pitch/Yaw", "Hedefe uzaklık",
            "Hedefe varış", "Hover kararlı", "Hedefe varış süresi", "Link-restore (model)", "Tahmini röle PDR", "UDP rx/tx",
        ];
        for (int i = 0; i < keys.Length; i++)
        {
            StatusGrid.RowDefinitions.Add(new RowDefinition());
            var k = new TextBlock { Text = keys[i], Style = (Style)FindResource("Key") };
            var v = new TextBlock { Style = (Style)FindResource("Val") };
            Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            StatusGrid.Children.Add(k); StatusGrid.Children.Add(v);
            _status[keys[i]] = v;
        }
    }

    private void Set(string key, string text, Brush? color = null)
    {
        var tb = _status[key];
        if (tb.Text != text) tb.Text = text;
        var c = color ?? FgBrush;
        if (tb.Foreground != c) tb.Foreground = c;
    }

    // ------------------------------------------------------------------ render loop

    private void OnRendering(object? sender, EventArgs e)
    {
        _frames++;
        if (_fpsWatch.Elapsed.TotalSeconds >= 1)
        {
            _fps = _frames / _fpsWatch.Elapsed.TotalSeconds;
            _frames = 0;
            _fpsWatch.Restart();
            FpsText.Text = $"{_fps:F0} FPS {(_fps >= 30 ? "✓" : "(< 30!)")}";
            FpsText.Foreground = _fps >= 30 ? GoodBrush : BadBrush;
            FpsBadge.Background = new SolidColorBrush(_fps >= 30 ? Color.FromArgb(40, 74, 222, 128) : Color.FromArgb(50, 248, 113, 113));
        }
        double now = _frameClock.Elapsed.TotalSeconds, dt = now - _lastFrameTime;
        _lastFrameTime = now;

        var s = _engine.Snapshot;
        _pose.Update(s, dt);
        var pose = _pose.Position;
        var drawn = new Vec3(pose.X, pose.Y, pose.Z);
        _renderer.UpdateDrone(pose, _pose.Attitude, dt, s.Running);
        _renderer.UpdateTarget(s, _engine.CurrentWaypoint);
        _drawnA = _pose.NodeA; _drawnB = _pose.NodeB;
        _renderer.UpdateNodes(_drawnA, _pose.HeadingA, _drawnB, _pose.HeadingB);
        _renderer.UpdateRoutes(s.NodeA, _drawnA, s.NodeB, _drawnB);
        _renderer.UpdateLinks(_drawnA, _pose.HeadingA, _drawnB, _pose.HeadingB, drawn, s.Channel);
        if (s.LastPlan is { } lp && s.LastPlanTime != _shownPlanTime)
        {
            _shownPlanTime = s.LastPlanTime;
            ShowPlan(lp, s.NodeA?.Position ?? _drawnA, s.NodeB?.Position ?? _drawnB, $"Otomatik FR4 (t = {s.LastPlanTime:F1} s, araçların o anki konumu)");
        }

        var vel = s.State.Velocity;
        _rig!.Update(_renderer.DronePosition, new Vector3D(vel.X, vel.Y, vel.Z), dt, FollowCheck.IsChecked == true);
        if (_rig.Mode == ViewMode.TopDown) UpdateScaleBar();
        else
        {
            // Mini-map arrow: travel direction in the chase view, the drone's nose otherwise.
            double heading = _rig.Mode == ViewMode.Chase ? System.Math.Atan2(_rig.Heading.Y, _rig.Heading.X) : YawRad(s);
            _mini!.Update(drawn, heading, s.HasTarget ? s.Target : null, _drawnA, _drawnB, s.NodeA, s.NodeB, s.Channel);
        }

        if (s.SimTime < _lastSimTime) // reset happened
        {
            _charts.Clear();
            _renderer.ClearTrail();
            _lastChartTime = _lastTrailTime = -1;
        }
        _lastSimTime = s.SimTime;

        if (s.Running && s.SimTime - _lastTrailTime >= 0.5)
        {
            _lastTrailTime = s.SimTime;
            _renderer.UpdateTrail(s.State.Position);
        }
        if (s.SimTime - _lastChartTime >= 0.1)
        {
            _lastChartTime = s.SimTime;
            _charts.Add(s);
        }
        if (_fpsWatch.Elapsed.TotalSeconds < _lastChartInvalidate || _fpsWatch.Elapsed.TotalSeconds - _lastChartInvalidate >= 0.25)
        {
            _lastChartInvalidate = _fpsWatch.Elapsed.TotalSeconds;
            _charts.Invalidate(s.SimTime);
            UpdateStatus(s);
        }
    }

    private void UpdateStatus(SimSnapshot s)
    {
        var p = s.State.Position; var v = s.State.Velocity;
        var (r, pi, y) = s.EulerDeg;
        Set("Sim zamanı", $"{s.SimTime:F1} s {(s.Running ? "▶" : "⏸")} {(s.Scenario == Scenario.FullFlight ? "tam görev" : "hedefte başlat")}");
        // Launch rule: the UAV stays on vehicle A while the direct A↔B link works.
        var (phase, phaseBrush) = s.Scenario == Scenario.StartAtTarget ? ("Hedefte (yalnızca PDR)", FgBrush)
            : !s.Running && s.SimTime == 0 ? ("Hazır · Başlat'a basın", MutedBrush)
            : s.Phase switch
            {
                MissionPhase.Standby => ("Araçta · A↔B link yeterli", GoodBrush),
                MissionPhase.LaunchPending => ($"Link zayıf · kalkış {System.Math.Max(0, s.LaunchDelay - (s.SimTime - (s.LinkLostAt ?? s.SimTime))):F1} s", WarnBrush),
                MissionPhase.Returning => (s.NodeA is { Moving: true } ? "A'ya dönüyor · araç hareketli, üstünde takip"
                                           : s.State.Position.Z - _scene.Home.Z < _engine.ReturnHoverHeightM + 1 && HorizontalGap(s.State.Position, _scene.Home) < 3 ? "A aracına iniyor"
                                           : "A'ya dönüyor · A↔B link geri geldi", GoodBrush),
                _ when s.LinkOkSince is { } ok && s.LaunchTime is not null => ($"Uçuşta · A↔B link güçlendi, dönüş {System.Math.Max(0, s.ReturnDelay - (s.SimTime - ok)):F1} s", WarnBrush),
                _ => (s.LaunchTime is { } lt ? $"Uçuşta · kalkış {lt:F1} s" : "Uçuşta", FgBrush),
            };
        Set("Görev", phase, phaseBrush);
        var ms = _engine.Config.Mission;
        Set("A↔B ort. marj", double.IsNaN(s.DirectMarginAvgDb) ? "-" : $"{s.DirectMarginAvgDb:F1} dB · kalkış <{ms.LaunchMarginDb:F0} · dönüş ≥{ms.ReturnMarginDb:F0}",
            double.IsNaN(s.DirectMarginAvgDb) ? MutedBrush : s.DirectMarginAvgDb >= ms.LaunchMarginDb ? GoodBrush : s.DirectMarginAvgDb >= 0 ? WarnBrush : BadBrush);
        Set("Node A", VehicleText(s.NodeA), s.NodeA is { Moving: true } ? FgBrush : MutedBrush);
        Set("Node B", VehicleText(s.NodeB), s.NodeB is { Moving: true } ? FgBrush : MutedBrush);
        Set("Gerçek zaman oranı", s.Running ? $"{s.RealTimeFactor:F2}×" : "-");
        Set("Konum (E,N,U)", $"{p.X,7:F1} {p.Y,7:F1} {p.Z,6:F1} m");
        Set("Hız", $"{v.Length:F2} m/s");
        Set("Roll/Pitch/Yaw", $"{r,5:F1}° {pi,5:F1}° {y,6:F1}°");
        Set("Hedefe uzaklık", double.IsNaN(s.DistanceToTarget) ? "hedef yok" : $"{s.DistanceToTarget:F1} m");
        Set("Hedefe varış", s.Arrived ? "EVET" : "hayır", s.Arrived ? GoodBrush : MutedBrush);
        Set("Hover kararlı", s.HoverStable ? $"EVET (RMS {s.HoverRms:F2} m)" : s.Arrived ? $"bekleniyor (RMS {s.HoverRms:F2} m)" : "-",
            s.HoverStable ? GoodBrush : MutedBrush);
        Set("Hedefe varış süresi", s.TimeToTarget is { } tt ? $"{tt:F1} s" : "-");
        Set("Link-restore (model)", s.LinkRestoreTime is { } lr ? $"{lr:F1} s (kopuştan)" : "-");
        Set("Tahmini röle PDR", double.IsNaN(s.PredictedRelayPdr) ? "-" : $"{s.PredictedRelayPdr * 100:F1} %",
            s.PredictedRelayPdr >= 0.9 ? GoodBrush : BadBrush);
        Set("UDP rx/tx", _bridge is null ? "kapalı" : $"{_bridge.Link.Received} / {_bridge.Link.Sent}");

        if (s.Channel is { } ct)
        {
            int i = 0;
            foreach (var l in ct.Links)
            {
                string name = l.Link switch { LinkId.AB => "A↔B   ", LinkId.AR => "A↔Röle", _ => "Röle↔B" };
                _channelRows[i].Text = $"{name} {l.RssiDbm,6:F1}dBm SNR{l.SnrDb,6:F1} P{l.PacketSuccess,5:F2} {FresnelText(l.Fresnel, l.FresnelClearancePct, l.BuildingsCrossed)}" +
                                       (l.ObstacleLossDb >= 0.5 ? $" kayıp {l.ObstacleLossDb:F0}dB" : "");
                var c = SceneRenderer.MarginColor(l.MarginDb);
                _channelRows[i].Background = new SolidColorBrush(Color.FromArgb(55, c.R, c.G, c.B));
                i++;
            }
        }
    }

    private void AddEvent(string text)
    {
        EventList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss} {text}");
        while (EventList.Items.Count > 300) EventList.Items.RemoveAt(EventList.Items.Count - 1);
    }

    // ------------------------------------------------------------------ controls

    private Scenario SelectedScenario => ScenarioBox.SelectedIndex == 1 ? Scenario.StartAtTarget : Scenario.FullFlight;

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!_engine.Snapshot.Running && _engine.Snapshot.SimTime == 0 && _engine.Snapshot.Scenario != SelectedScenario)
            _engine.Reset(SelectedScenario, ReadTarget());
        _engine.Start();
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => _engine.Pause();

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _engine.Reset(SelectedScenario, ReadTarget());
        _renderer.ClearTrail();
        _charts.Clear();
    }

    private void ApplyTarget_Click(object sender, RoutedEventArgs e)
    {
        if (ReadTarget() is { } t) _engine.SetTarget(t);
    }

    private static string VehicleText(NodeSnapshot? n) => n is null ? "-"
        : n.Moving ? $"→ ({n.Destination!.Value.X:F0}, {n.Destination.Value.Y:F0}) · {n.SpeedMps:F1} m/s · {n.RemainingM:F0} m kaldı"
        : $"duruyor ({n.Position.X:F0}, {n.Position.Y:F0})";

    /// <summary>What the orbit/top views frame: both vehicles and their destinations (snapshot or the destination boxes).</summary>
    private IReadOnlyList<Vec3> FramePoints()
    {
        var s = _engine.Snapshot;
        var pts = new List<Vec3> { CurrentNodeA, CurrentNodeB };
        foreach (var (n, eb, nb) in new[] { (s.NodeA, DestAE, DestAN), (s.NodeB, DestBE, DestBN) })
        {
            if (n?.Destination is { } d) pts.Add(d);
            else if (double.TryParse(eb.Text, NumberStyles.Float, Inv, out double x) && double.TryParse(nb.Text, NumberStyles.Float, Inv, out double y))
                pts.Add(new Vec3(x, y, 0));
        }
        return pts;
    }

    /// <summary>Short Fresnel state text: "açık %78", "kısmi %20", "kesik" / "bina×2".</summary>
    private static string FresnelText(FresnelState s, double clearancePct, int buildings) => s switch
    {
        FresnelState.Clear => clearancePct >= 999 ? "açık" : $"açık %{clearancePct:F0}",
        FresnelState.Partial => $"kısmi %{System.Math.Max(0, clearancePct):F0}",
        _ => buildings > 0 ? $"kesik bina×{buildings}" : "kesik tepe",
    };

    private Vec3 CurrentNodeA => _engine.Snapshot.NodeA?.Position ?? _scene.NodeA;
    private Vec3 CurrentNodeB => _engine.Snapshot.NodeB?.Position ?? _scene.NodeB;

    private void Plan_Click(object sender, RoutedEventArgs e) => RunPlan(CurrentNodeA, CurrentNodeB);

    /// <summary>FR4 for the given node positions; fills the target boxes and returns the aerial point (if any).</summary>
    private Vec3? RunPlan(Vec3 nodeA, Vec3 nodeB)
    {
        var sw = Stopwatch.StartNew();
        var plan = new RelayPlanner(_engine.Propagation).Plan(nodeA, nodeB);
        ShowPlan(plan, nodeA, nodeB, null, sw.ElapsedMilliseconds);
        return plan.Aerial?.Position;
    }

    private void ShowPlan(RelayPlan plan, Vec3 nodeA, Vec3 nodeB, string? title, long? ms = null)
    {
        var direct = _engine.Propagation.Compute(RadioEndpoint.Vertical(nodeA), RadioEndpoint.Vertical(nodeB));
        var lines = new List<string>();
        if (title is not null) lines.Add(title);
        lines.Add($"Doğrudan A↔B: marj {direct.MarginDb:F1} dB, {FresnelText(direct.Fresnel, direct.FresnelClearancePct, direct.BuildingsCrossed)}" +
                  $", kırınım {direct.DiffractionLossDb:F1} dB" +
                  (direct.BuildingsCrossed > 0 ? $", uygulanan engel kaybı {direct.ObstacleLossDb:F1} dB" : ""));
        if (plan.Aerial is { } a)
        {
            SetTargetBoxes(a.Position);
            lines.Add($"Havadaki röle{(plan.AerialDegraded ? " (DEGRADED)" : "")}: ({a.Position.X:F0}, {a.Position.Y:F0}, {a.Position.Z:F0}) m, " +
                      $"marj A {a.LinkA.MarginDb:F1} / B {a.LinkB.MarginDb:F1} dB, " +
                      $"Fresnel A {FresnelText(a.LinkA.Fresnel, a.LinkA.FresnelClearancePct, a.LinkA.BuildingsCrossed)} / B {FresnelText(a.LinkB.Fresnel, a.LinkB.FresnelClearancePct, a.LinkB.BuildingsCrossed)}");
        }
        if (plan.Accessible is { } g)
        {
            lines.Add($"Erişilebilir nokta{(plan.AccessibleDegraded ? " (DEGRADED)" : "")}: {g.Label}, marj A {g.LinkA.MarginDb:F1} / B {g.LinkB.MarginDb:F1} dB");
            _renderer.HighlightAccessible(g.Position);
        }
        else _renderer.HighlightAccessible(null);
        lines.Add($"{plan.CandidatesEvaluated} aday" + (ms is { } t ? $", {t} ms" : ""));
        PlanText.Text = string.Join("\n", lines);
    }

    // ------------------------------------------------------------------ node positions

    private void SetNodeBoxes(Vec3 a, Vec3 b)
    {
        NodeAE.Text = a.X.ToString("F1", Inv); NodeAN.Text = a.Y.ToString("F1", Inv);
        NodeBE.Text = b.X.ToString("F1", Inv); NodeBN.Text = b.Y.ToString("F1", Inv);
    }

    /// <summary>Reads one node from its boxes; keeps the node's antenna height above ground. Null + message if invalid.</summary>
    private Vec3? ReadNode(string name, TextBox e, TextBox n, Vec3 current)
    {
        if (!double.TryParse(e.Text, NumberStyles.Float, Inv, out double x) || !double.TryParse(n.Text, NumberStyles.Float, Inv, out double y))
        {
            NodeError($"{name}: geçersiz koordinat (ondalık ayırıcı nokta olmalı).");
            return null;
        }
        if (System.Math.Abs(x) > _scene.Extent || System.Math.Abs(y) > _scene.Extent)
        {
            NodeError($"{name}: sahne sınırı dışında (±{_scene.Extent:F0} m).");
            return null;
        }
        double agl = current.Z - _scene.Terrain.HeightAt(current.X, current.Y);
        var p = new Vec3(x, y, _scene.Terrain.HeightAt(x, y) + agl);
        if (!_engine.GroundRoutes.IsFree(x, y))
        {
            var near = _scene.Buildings.FirstOrDefault(b => b.ContainsXY(x, y, _engine.GroundRoutes.HardMarginM));
            NodeError($"{name}: {(near is null ? "araç buraya giremez" : $"'{near.Name}' binasının içinde ya da duvarına çok yakın")}; binanın dışında bir nokta seçin.");
            return null;
        }
        return p;
    }

    private void NodeError(string msg)
    {
        NodeText.Text = msg;
        NodeText.Foreground = BadBrush;
    }

    private void ApplyNodes_Click(object sender, RoutedEventArgs e)
    {
        if (ReadNode("Node A", NodeAE, NodeAN, CurrentNodeA) is not { } a || ReadNode("Node B", NodeBE, NodeBN, CurrentNodeB) is not { } b) return;
        _engine.SetNodePositions(a, b);
        var target = RunPlan(a, b);
        string msg = $"Araçlar yerleştirildi: A ({a.X:F0}, {a.Y:F0}), B ({b.X:F0}, {b.Y:F0}), arası {Vec3.Distance(a, b):F0} m.";
        if (target is { } t && AutoPlanCheck.IsChecked == true)
        {
            _engine.SetTarget(t);
            msg += " FR4 hedefi drone'a gönderildi.";
        }
        else if (target is not null) msg += " Yeni hedef için 'Hedefi uygula'.";
        NodeText.Text = msg;
        NodeText.Foreground = MutedBrush;
    }

    private void PickA_Click(object sender, RoutedEventArgs e) => BeginPick('A', false);
    private void PickB_Click(object sender, RoutedEventArgs e) => BeginPick('B', false);
    private void ArrowA_Click(object sender, RoutedEventArgs e) => BeginPick('A', true);
    private void ArrowB_Click(object sender, RoutedEventArgs e) => BeginPick('B', true);

    private void BeginPick(char node, bool destination)
    {
        _pick = (node, destination);
        Viewport.Cursor = Cursors.Cross;
        ViewHint.Text = destination ? $"Node {node} nereye gitsin? Zemine sol tıklayın · Esc: iptal"
                                    : $"Node {node} başlangıç konumu için zemine sol tıklayın · Esc: iptal";
    }

    private void EndPick()
    {
        _pick = null;
        Viewport.Cursor = null;
        UpdateViewHint();
    }

    private static double HorizontalGap(Vec3 a, Vec3 b) => System.Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private Vec3? GroundAt(MouseEventArgs e) => GroundAt(e.GetPosition(Viewport.Viewport));

    /// <summary>
    /// Ground point under the cursor. On hilly terrain the view ray is marched from the camera
    /// (≈2 m steps) until it goes below the ground, then refined by bisection, so a click on a
    /// slope lands where it is drawn. Flat ground uses the plane intersection directly.
    /// </summary>
    private Vec3? GroundAt(Point screen)
    {
        var t = _scene.Terrain;
        if (t.Heights is not null && HelixToolkit.Wpf.Viewport3DHelper.Point2DtoRay3D(Viewport.Viewport, screen) is { } ray)
        {
            var o = ray.Origin; var d = ray.Direction; d.Normalize();
            double Above(double s) => o.Z + d.Z * s - t.HeightAt(o.X + d.X * s, o.Y + d.Y * s);
            double prev = 0, limit = _scene.Extent * 8;
            if (Above(0) > 0)
                for (double s = 2; s < limit; s += 2 + s * 0.002)
                {
                    if (Above(s) <= 0)
                    {
                        double lo = prev, hi = s;
                        for (int k = 0; k < 30; k++) { double m = (lo + hi) / 2; if (Above(m) > 0) lo = m; else hi = m; }
                        double x = o.X + d.X * hi, y = o.Y + d.Y * hi;
                        return new Vec3(x, y, t.HeightAt(x, y));
                    }
                    prev = s;
                }
        }
        var hit = HelixToolkit.Wpf.Viewport3DHelper.UnProject(Viewport.Viewport, screen,
                                                              new Point3D(0, 0, t.FlatHeight), new Vector3D(0, 0, 1));
        return hit is { } g ? new Vec3(g.X, g.Y, t.HeightAt(g.X, g.Y)) : null;
    }

    private Point ScreenOf(Vec3 p) =>
        HelixToolkit.Wpf.Viewport3DHelper.Point3DtoPoint2D(Viewport.Viewport, new Point3D(p.X, p.Y, _scene.Terrain.HeightAt(p.X, p.Y) + 1.2));

    private void Viewport_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_pick is { } pick)
        {
            e.Handled = true;
            var hit = GroundAt(e);
            EndPick();
            if (hit is not { } g) return;
            if (pick.Destination) { SetDestBoxes(pick.Node, g); SendDestination(pick.Node, g); return; }
            if (pick.Node == 'A') { NodeAE.Text = g.X.ToString("F1", Inv); NodeAN.Text = g.Y.ToString("F1", Inv); }
            else { NodeBE.Text = g.X.ToString("F1", Inv); NodeBN.Text = g.Y.ToString("F1", Inv); }
            ApplyNodes_Click(this, new RoutedEventArgs());
            return;
        }

        // Press on a vehicle and drag: draws the destination arrow (camera does not rotate meanwhile).
        if (!BeginDragAt(e.GetPosition(Viewport.Viewport))) return;
        e.Handled = true;
        Viewport.CaptureMouse();
    }

    /// <summary>Starts an arrow drag if <paramref name="mouse"/> (viewport pixels) is on a vehicle.</summary>
    private bool BeginDragAt(Point mouse)
    {
        var ground = GroundAt(mouse);
        char? grabbed = null; double best = double.MaxValue;
        foreach (var (node, pos) in new[] { ('A', _drawnA), ('B', _drawnB) })
        {
            var sp = ScreenOf(pos);
            double px = double.IsFinite(sp.X) ? (sp - mouse).Length : double.MaxValue;
            double m = ground is { } g ? System.Math.Sqrt((g.X - pos.X) * (g.X - pos.X) + (g.Y - pos.Y) * (g.Y - pos.Y)) : double.MaxValue;
            if ((px < 26 || m < 4) && System.Math.Min(px, m * 10) < best) { best = System.Math.Min(px, m * 10); grabbed = node; }
        }
        if (grabbed is not { } n) return false;
        _dragNode = n;
        Viewport.Cursor = Cursors.Cross;
        ViewHint.Text = $"Node {n}: gideceği yere sürükleyip bırakın · Esc: iptal";
        return true;
    }

    private void Viewport_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragNode is not null) DragTo(e.GetPosition(Viewport.Viewport));
    }

    private void DragTo(Point mouse)
    {
        if (_dragNode is not { } n) return;
        var from = n == 'A' ? _drawnA : _drawnB;
        var to = GroundAt(mouse);
        bool ok = to is { } t && _engine.GroundRoutes.IsFree(t.X, t.Y);
        _renderer.SetDragArrow(from, to, ok);
        if (to is { } tt)
            ViewHint.Text = $"Node {n} → ({tt.X:F0}, {tt.Y:F0}) · {Vec3.Distance(new Vec3(from.X, from.Y, 0), new Vec3(tt.X, tt.Y, 0)):F0} m" +
                            (ok ? " · bırakın (Esc: iptal)" : " · buraya araç giremez");
    }

    private void Viewport_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragNode is null) return;
        e.Handled = true;
        DropAt(e.GetPosition(Viewport.Viewport));
    }

    private void DropAt(Point mouse)
    {
        if (_dragNode is not { } n) return;
        var to = GroundAt(mouse);
        var from = n == 'A' ? _drawnA : _drawnB;
        EndDrag();
        if (to is not { } t) return;
        if (Vec3.Distance(new Vec3(from.X, from.Y, 0), new Vec3(t.X, t.Y, 0)) < 5) return; // a click, not an arrow
        SetDestBoxes(n, t);
        SendDestination(n, t);
    }

    private void EndDrag()
    {
        _dragNode = null;
        Viewport.ReleaseMouseCapture();
        Viewport.Cursor = null;
        _renderer.SetDragArrow(null, null, true);
        UpdateViewHint();
    }

    // ------------------------------------------------------------------ vehicle movement

    private void SetDestBoxes(char node, Vec3 d)
    {
        var (e, n) = node == 'A' ? (DestAE, DestAN) : (DestBE, DestBN);
        e.Text = d.X.ToString("F1", Inv); n.Text = d.Y.ToString("F1", Inv);
    }

    /// <summary>Validates and sends one vehicle to <paramref name="d"/> at the slider speed.</summary>
    private bool SendDestination(char node, Vec3 d)
    {
        var routes = _engine.GroundRoutes;
        if (!routes.IsFree(d.X, d.Y))
        {
            NodeError($"Node {node}: hedef bir binanın içinde/duvarına çok yakın ya da sahne dışında.");
            return false;
        }
        var from = node == 'A' ? CurrentNodeA : CurrentNodeB;
        var route = routes.Plan(from, d);
        if (route is null)
        {
            NodeError($"Node {node}: bu noktaya kara yolu bulunamadı.");
            return false;
        }
        _engine.SetNodeDestination(node, d, VehicleSpeed.Value);
        double len = GroundRoutePlanner.Length(from, route);
        NodeText.Text = $"Node {node} → ({d.X:F0}, {d.Y:F0}): {len:F0} m, {VehicleSpeed.Value:F1} m/s ile ≈ {len / VehicleSpeed.Value:F0} s" +
                        (route.Count > 1 ? $", binaların etrafından {route.Count} parça" : "") +
                        (_engine.Snapshot.Running ? "." : ". Başlat'a basınca yola çıkar.");
        NodeText.Foreground = MutedBrush;
        return true;
    }

    private void SendDestinations_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (node, eb, nb) in new[] { ('A', DestAE, DestAN), ('B', DestBE, DestBN) })
        {
            if (string.IsNullOrWhiteSpace(eb.Text) && string.IsNullOrWhiteSpace(nb.Text)) continue;
            if (!double.TryParse(eb.Text, NumberStyles.Float, Inv, out double x) || !double.TryParse(nb.Text, NumberStyles.Float, Inv, out double y))
            {
                NodeError($"Node {node} hedefi: geçersiz koordinat (ondalık ayırıcı nokta olmalı).");
                return;
            }
            if (!SendDestination(node, new Vec3(x, y, 0))) return;
        }
    }

    private void StopVehicles_Click(object sender, RoutedEventArgs e)
    {
        _engine.SetNodeDestination('A', null);
        _engine.SetNodeDestination('B', null);
        DestAE.Text = DestAN.Text = DestBE.Text = DestBN.Text = "";
        NodeText.Text = "Araçlar durduruldu; hedefler silindi.";
        NodeText.Foreground = MutedBrush;
    }

    private void VehicleSpeed_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VehicleSpeedText is null || _engine is null) return; // during InitializeComponent
        VehicleSpeedText.Text = $"{e.NewValue:F1} m/s";
        _engine.SetNodeSpeed('A', e.NewValue);
        _engine.SetNodeSpeed('B', e.NewValue);
    }

    private void AutoPlan_Click(object sender, RoutedEventArgs e) => _engine.SetAutoRelayPlanning(AutoPlanCheck.IsChecked == true);

    private Vec3? ReadTarget()
    {
        if (double.TryParse(TargetE.Text, NumberStyles.Float, Inv, out double e) &&
            double.TryParse(TargetN.Text, NumberStyles.Float, Inv, out double n) &&
            double.TryParse(TargetU.Text, NumberStyles.Float, Inv, out double u))
            return new Vec3(e, n, u);
        AddEvent("Geçersiz hedef koordinatı (ondalık ayırıcı olarak nokta kullanın).");
        return null;
    }

    private void SetTargetBoxes(Vec3 t)
    {
        TargetE.Text = t.X.ToString("F1", Inv);
        TargetN.Text = t.Y.ToString("F1", Inv);
        TargetU.Text = t.Z.ToString("F1", Inv);
    }

    private void Wind_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_engine is null) return; // during InitializeComponent
        UpdateWindLabels();
        _engine.SetWind(new WindSettings
        {
            MeanSpeed = WindSpeed.Value,
            DirectionFromDeg = WindDir.Value,
            GustSigma = WindGust.Value,
            GustTimeConstant = _config.Wind.GustTimeConstant,
        });
    }

    private void UpdateWindLabels()
    {
        WindSpeedText.Text = $"{WindSpeed.Value:F1} m/s";
        WindDirText.Text = $"{WindDir.Value:F0}°";
        WindGustText.Text = $"{WindGust.Value:F1} m/s";
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        string dir = _engine.CurrentLogDirectory ?? _engine.LogRoot;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void ResetCamera_Click(object sender, RoutedEventArgs e)
    {
        FollowCheck.IsChecked = false;
        _rig?.Reset(_renderer.DronePosition);
    }

    // ------------------------------------------------------------------ camera views

    private static double YawRad(SimSnapshot s)
    {
        var x = s.State.Attitude.Rotate(new Vec3(1, 0, 0));
        return System.Math.Atan2(x.Y, x.X);
    }

    private void View_Checked(object sender, RoutedEventArgs e)
    {
        if (_rig is null) return; // during InitializeComponent
        SetView(ViewTop.IsChecked == true ? ViewMode.TopDown : ViewChase.IsChecked == true ? ViewMode.Chase : ViewMode.Orbit);
    }

    private void SetView(ViewMode mode)
    {
        var s = _engine.Snapshot;
        // Chase starts looking along the way to the target (or along the drone's nose).
        var drone = s.State.Position;
        var toTarget = s.HasTarget ? s.Target - drone : new Vec3(0, 0, 0);
        double yaw = YawRad(s);
        var heading = new Vec3(toTarget.X, toTarget.Y, 0).Length > 2
            ? new Vector3D(toTarget.X, toTarget.Y, 0)
            : new Vector3D(System.Math.Cos(yaw), System.Math.Sin(yaw), 0);
        _renderer.ApplyView(mode);
        _rig!.SetMode(mode, SceneRenderer.P(drone), heading);
        MiniMapCard.Visibility = mode == ViewMode.TopDown ? Visibility.Collapsed : Visibility.Visible;
        TopOverlay.Visibility = mode == ViewMode.TopDown ? Visibility.Visible : Visibility.Collapsed;
        UpdateViewHint();
    }

    private void UpdateViewHint() => ViewHint.Text = _rig!.Mode switch
    {
        ViewMode.TopDown => "2D Kuş bakışı · orta tık / Shift+sağ tık: kaydır · tekerlek: yakınlaş · 1/2/3: görünüm değiştir",
        ViewMode.Chase => $"Drone arkası · tekerlek: kamera mesafesi ({_rig.ChaseDistance:F0} m) · 1/2/3: görünüm değiştir",
        _ => "3D Serbest · sağ tık: döndür · orta tık: kaydır · tekerlek: yakınlaş · 1/2/3: görünüm değiştir",
    };

    private void UpdateScaleBar()
    {
        double mpp = _rig!.MetersPerPixel;
        if (double.IsNaN(mpp) || mpp <= 0) return;
        double[] nice = [5, 10, 20, 25, 50, 100, 200, 250, 500, 1000];
        double len = nice.FirstOrDefault(n => n / mpp >= 70, 1000);
        double px = len / mpp;
        if (System.Math.Abs(ScaleBar.Width - px) > 0.5) ScaleBar.Width = px;
        string txt = $"{len:F0} m";
        if (ScaleText.Text != txt) ScaleText.Text = txt;
    }

    private void Viewport_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_rig?.Mode != ViewMode.Chase) return;
        _rig.ChaseDistance = System.Math.Clamp(_rig.ChaseDistance * (e.Delta > 0 ? 0.88 : 1.14), 5, 90);
        UpdateViewHint();
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _dragNode is not null) { EndDrag(); e.Handled = true; return; }
        if (e.Key == Key.Escape && _pick is not null) { EndPick(); e.Handled = true; return; }
        if (Keyboard.FocusedElement is TextBox) return;
        switch (e.Key)
        {
            case Key.D1: case Key.NumPad1: ViewOrbit.IsChecked = true; e.Handled = true; break;
            case Key.D2: case Key.NumPad2: ViewTop.IsChecked = true; e.Handled = true; break;
            case Key.D3: case Key.NumPad3: ViewChase.IsChecked = true; e.Handled = true; break;
        }
    }
}
