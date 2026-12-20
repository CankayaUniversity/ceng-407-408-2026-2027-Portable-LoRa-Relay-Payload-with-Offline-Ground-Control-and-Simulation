using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Gcs.Core.Mission;
using Gcs.Core.Serial;
using Gcs.Core.Session;
using RelaySim.Core.Math;
using RelaySim.Core.Sim;
using RelaySim.Core.World;
using RelaySim.Protocol;

namespace Gcs.App;

/// <summary>
/// Stage 4 (#9): offline map, FR4 relay calculation and the UDP link to the simulation (FR8).
/// FR4 and the simulation are for the command role only.
/// </summary>
public partial class MainWindow
{
    private const int TrailLength = 900;   // ≈ 45 s of sim_state at 20 Hz

    private readonly DispatcherTimer _mapTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly List<Vec3> _trail = [];
    private SimConfig _simConfig = new();
    private CampusScene? _scene;
    private RelayAdvisor? _advisor;
    private SimLink? _sim;
    private LinkLossDetector _loss = new();
    private RelayAdvice? _advice;
    private bool _planning;
    private bool _adviceSent;
    private double _lastSimTime = -1;
    private string _lastPhase = "";
    private int _pingTick;
    /// <summary>The operator wants the simulation link: it comes back after a visit to the field role.</summary>
    private bool _simWanted;
    private DateTime _lastAutoPlanUtc = DateTime.MinValue;

    private bool CommandRole => _session.Role == GcsRole.Command;

    private void InitMission()
    {
        try { _simConfig = SimConfig.Load(RepoPaths.Config); }
        catch (Exception ex) { Note(AlertLevel.Warning, "scene", $"sim-params.json okunamadı, varsayılanlar kullanılıyor: {ex.Message}"); }
        var m = _simConfig.Mission;
        _loss = new LinkLossDetector(m.LaunchMarginDb, m.ReturnMarginDb, m.MarginAverageS);
        _loss.LinkLost += reason => OnLinkLost(reason);
        _loss.LinkRestored += reason => Note(AlertLevel.Info, "fr4", $"Doğrudan link geri geldi ({reason})");
        PlanText.Text = "Harita yükleniyor…";
        _mapTimer.Tick += (_, _) => MissionTick();
        _mapTimer.Start();
    }

    /// <summary>Loads the scene off the UI thread (the DEM grid takes a moment).</summary>
    private async Task LoadSceneAsync()
    {
        string path = Arg("--scene") ?? RepoPaths.DefaultScene;
        try
        {
            var rf = _simConfig.Rf;
            (_scene, _advisor) = await Task.Run(() =>
            {
                var scene = SceneLoader.Load(path);
                return (scene, new RelayAdvisor(scene, rf));
            });
            Map.Scene = _scene;
            PlanText.Text = $"{_scene.Name}: {_scene.Buildings.Count} bina. Link kopunca röle noktası burada görünür.";
        }
        catch (Exception ex)
        {
            PlanText.Text = $"Sahne yüklenemedi: {ex.Message}";
            Note(AlertLevel.Critical, "scene", $"Harita sahnesi yüklenemedi ({Path.GetFileName(path)}): {ex.Message}");
        }
        UpdateMissionUi();
    }

    private void Note(AlertLevel level, string key, string text) => _session.Note(level, key, text, DateTime.UtcNow);

    /// <summary>Every node message, after the session has applied it.</summary>
    private void OnNodeMessage(NodeMessage m)
    {
        if (m is Alert a) _loss.OnNodeAlert(a);
    }

    // ------------------------------------------------------------------ FR4

    private void OnLinkLost(string reason)
    {
        Note(AlertLevel.Warning, "fr4", $"Doğrudan A–B linki kayıp ({reason})");
        if (CommandRole && AutoRelayBox.IsChecked == true) _ = PlanAsync(sendWhenDone: true);
    }

    private async void Plan_Click(object sender, RoutedEventArgs e) => await PlanAsync(sendWhenDone: false);

    private async Task PlanAsync(bool sendWhenDone)
    {
        if (_advisor is null || _planning || !CommandRole) return;
        var now = DateTime.UtcNow;
        var (a, b) = NodeLocator.Resolve(_advisor, _session, _sim?.LastState, _sim?.LastStateUtc, now);
        string source = NodeLocator.Describe(a, b);
        _planning = true;
        if (sendWhenDone) _lastAutoPlanUtc = now;
        UpdateMissionUi();
        PlanText.Text = $"Hesaplanıyor… (konum: {source})";
        try
        {
            _advice = await _advisor.PlanAsync(a.Position, b.Position, source);
            _adviceSent = false;
            ShowAdvice(_advice);
            if (sendWhenDone && _sim is not null) await SendAdviceAsync(startIfIdle: true);
        }
        catch (Exception ex)
        {
            PlanText.Text = $"FR4 hatası: {ex.Message}";
            Note(AlertLevel.Critical, "fr4", $"Röle hesabı başarısız: {ex.Message}");
        }
        finally
        {
            _planning = false;
            UpdateMissionUi();
        }
    }

    private void ShowAdvice(RelayAdvice r)
    {
        string Agl(Vec3 p) => FormattableString.Invariant($"{p.Z - _scene!.Terrain.HeightAt(p.X, p.Y):F0} m AGL");
        var lines = new List<string>
        {
            FormattableString.Invariant($"Doğrudan A–B: marj {r.Direct.MarginDb:F1} dB, {r.Direct.BuildingsCrossed} bina, {r.Direct.DistanceM:F0} m"),
        };
        if (r.Aerial is { } c)
        {
            var (lat, lon, _) = _advisor!.ToGeo(c.Position);
            lines.Add(FormattableString.Invariant(
                $"Hava rölesi: ({c.Position.X:F0}, {c.Position.Y:F0}) m · {Agl(c.Position)} · {lat:F5}, {lon:F5}"));
            lines.Add(FormattableString.Invariant(
                $"   marj A {c.LinkA.MarginDb:F1} / B {c.LinkB.MarginDb:F1} dB{(r.Plan.AerialDegraded ? " · KISMİ (eşik sağlanmadı)" : " · uygun")}"));
        }
        else lines.Add("Hava rölesi: aday bulunamadı.");
        if (r.Accessible is { } g)
            lines.Add(FormattableString.Invariant(
                $"Yerden: {g.Label} · marj A {g.LinkA.MarginDb:F1} / B {g.LinkB.MarginDb:F1} dB{(r.Plan.AccessibleDegraded ? " · kısmi" : "")}"));
        lines.Add(FormattableString.Invariant($"{r.Plan.CandidatesEvaluated} aday · {r.Elapsed.TotalSeconds:F1} s · konum: {r.PositionSource}"));
        PlanText.Text = string.Join("\n", lines);

        if (r.Aerial is { } t)
            Note(r.Plan.AerialDegraded ? AlertLevel.Warning : AlertLevel.Info, "fr4", FormattableString.Invariant(
                $"FR4 hedefi ({t.Position.X:F0}, {t.Position.Y:F0}) {Agl(t.Position)}, tahmini marj A {t.LinkA.MarginDb:F1} / B {t.LinkB.MarginDb:F1} dB") +
                (r.Plan.AerialDegraded ? " (kısmi)" : ""));
        else
            Note(AlertLevel.Warning, "fr4", "FR4: uygun röle noktası bulunamadı");
        RefreshMap();
    }

    // ------------------------------------------------------------------ simulation (FR8)

    private void SimConnect_Click(object sender, RoutedEventArgs e)
    {
        if (_sim is null) StartSim();
        else
        {
            _simWanted = false;
            StopSim("operatör kapattı");
        }
    }

    private void StartSim()
    {
        _simWanted = true;
        if (_sim is not null || !CommandRole) return;
        var u = _simConfig.Udp;
        try
        {
            _sim = new SimLink(u.GcsPort, u.GcsHost, u.ListenPort);
        }
        catch (Exception ex)
        {
            Note(AlertLevel.Warning, "sim", $"UDP {u.GcsPort} açılamadı: {ex.Message}");
            return;
        }
        var sim = _sim;
        sim.TableReceived += t => Dispatcher.BeginInvoke(() => OnSimTable(sim, t));
        sim.EventReceived += ev => Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(sim, _sim) && ev.Kind is "link_lost" or "launch" or "arrived" or "hover_stable" or "link_restored" or "return" or "landed" or "no_target")
                Note(AlertLevel.Info, "sim", $"Simülasyon: {ev.Text}");
        });
        sim.Start();
        sim.Ping();
        Note(AlertLevel.Info, "sim", $"Simülasyon bağlantısı açıldı ({sim.Description})");
        UpdateMissionUi();
    }

    private void StopSim(string reason)
    {
        if (_sim is null) return;
        _sim.Dispose();
        _sim = null;
        _trail.Clear();
        _lastSimTime = -1;
        Note(AlertLevel.Info, "sim", $"Simülasyon bağlantısı kapandı ({reason})");
        UpdateMissionUi();
        RefreshMap();
    }

    private void OnSimTable(SimLink sim, ChannelTableMessage t)
    {
        if (!ReferenceEquals(sim, _sim)) return;
        if (t.Links.FirstOrDefault(l => l.Link == "AB") is { } ab) _loss.OnSimMargin(t.SimTime, ab.MarginDb);
        RefreshSimLinks();
    }

    private async void SendTarget_Click(object sender, RoutedEventArgs e) => await SendAdviceAsync(startIfIdle: false);

    /// <summary>Sends the FR4 aerial point as target_waypoint; with startIfIdle, starts the mission if the sim is paused.</summary>
    private async Task SendAdviceAsync(bool startIfIdle)
    {
        if (_sim is null || _advice?.Aerial is not { } c) return;
        bool running = _sim.IsAlive(DateTime.UtcNow);
        if (startIfIdle && !running)
        {
            await _sim.StartMissionAsync(c.Position);
            Note(AlertLevel.Info, "sim", FormattableString.Invariant($"Görev başlatıldı: reset(full_flight, hedef ({c.Position.X:F0}, {c.Position.Y:F0}, {c.Position.Z:F0})) + start"));
        }
        else
        {
            _sim.SendTarget(c, _advice.Plan.AerialDegraded);
            Note(AlertLevel.Info, "sim", FormattableString.Invariant($"target_waypoint gönderildi ({c.Position.X:F0}, {c.Position.Y:F0}, {c.Position.Z:F0})"));
        }
        _adviceSent = true;
        UpdateMissionUi();
    }

    private async void StartMission_Click(object sender, RoutedEventArgs e)
    {
        if (_sim is null) return;
        if (_advice?.Aerial is null) await PlanAsync(sendWhenDone: false);
        if (_advice?.Aerial is not { } c) return;
        await _sim.StartMissionAsync(c.Position);
        _adviceSent = true;
        _trail.Clear();
        Note(AlertLevel.Info, "sim", FormattableString.Invariant($"Görev başlatıldı: reset(full_flight, hedef ({c.Position.X:F0}, {c.Position.Y:F0}, {c.Position.Z:F0})) + start"));
        UpdateMissionUi();
    }

    private void SimPause_Click(object sender, RoutedEventArgs e)
    {
        if (_sim is null) return;
        if (_sim.IsAlive(DateTime.UtcNow)) _sim.Pause();
        else _sim.Resume();
    }

    private void SendNodes_Click(object sender, RoutedEventArgs e)
    {
        if (_sim is null || _advisor is null) return;
        var now = DateTime.UtcNow;
        // GPS (or scene) positions only: in the simulation's own positions there is nothing to send back.
        var (a, b) = NodeLocator.Resolve(_advisor, _session, null, null, now);
        _sim.SendNodePositions(a.Position, b.Position);
        Note(AlertLevel.Info, "sim", FormattableString.Invariant(
            $"node_positions gönderildi: A ({a.Position.X:F0}, {a.Position.Y:F0}), B ({b.Position.X:F0}, {b.Position.Y:F0}) · {NodeLocator.Describe(a, b)}"));
    }

    // ------------------------------------------------------------------ periodic refresh

    private void MissionTick()
    {
        var now = DateTime.UtcNow;
        if (_sim is not null)
        {
            if (++_pingTick % 5 == 0) _sim.Ping();   // once a second
            if (_sim.IsAlive(now) && _sim.LastState is { } s)
            {
                if (s.SimTime + 1e-6 < _lastSimTime) _trail.Clear();   // the simulation was reset
                _lastSimTime = s.SimTime;
                if (s.Position is { E: { } e, N: { } n, U: { } u })
                {
                    var p = new Vec3(e, n, u);
                    if (_trail.Count == 0 || (_trail[^1] - p).Length > 0.5) _trail.Add(p);
                    if (_trail.Count > TrailLength) _trail.RemoveRange(0, _trail.Count - TrailLength);
                }
                if (s.MissionPhase != _lastPhase)
                {
                    _lastPhase = s.MissionPhase;
                    UpdateMissionUi();
                }
                AutoReplan(s, now);
            }
            RefreshSimText(now);
        }
        RefreshMap();
    }

    /// <summary>
    /// FR4 also runs, without a new link-loss event, when the simulation needs a target:
    /// it waits for one (launch pending, no target), or the vehicles drove on while the relay is
    /// needed (same rule as the simulation's own re-planning: moved ReplanMoveM, at most every ReplanIntervalS).
    /// </summary>
    private void AutoReplan(SimState s, DateTime now)
    {
        if (!CommandRole || AutoRelayBox.IsChecked != true || _planning || _advisor is null) return;
        var m = _simConfig.Mission;
        if (now - _lastAutoPlanUtc < TimeSpan.FromSeconds(m.ReplanIntervalS)) return;

        // Waiting with no target: retry every 10 s at most (FR4 may find no point at all).
        bool waiting = s.MissionPhase == "launch_pending" && s.Target is null && now - _lastAutoPlanUtc >= TimeSpan.FromSeconds(10);
        bool moved = false;
        if (_loss.Lost && _advice is not null && s.MissionPhase is "launch_pending" or "airborne")
        {
            var (a, b) = NodeLocator.Resolve(_advisor, _session, s, now, now);
            moved = Horizontal(a.Position, _advice.NodeA) >= m.ReplanMoveM || Horizontal(b.Position, _advice.NodeB) >= m.ReplanMoveM;
        }
        if (!waiting && !moved) return;
        if (waiting) Note(AlertLevel.Info, "fr4", "Simülasyon kalkış için hedef bekliyor: FR4 çalışıyor");
        _ = PlanAsync(sendWhenDone: true);
    }

    private static double Horizontal(Vec3 p, Vec3 q) => System.Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y));

    private void RefreshSimText(DateTime now)
    {
        if (_sim is null)
        {
            SimText.Text = "bağlı değil";
            return;
        }
        var lines = new List<string> { _sim.Description };
        if (_sim.IsAlive(now) && _sim.LastState is { } s)
        {
            lines.Add(FormattableString.Invariant($"t = {s.SimTime,6:F1} s  · {PhaseName(s.MissionPhase)}"));
            if (s.Position is { U: { } u, E: { } e, N: { } n } && _scene is not null)
                lines.Add(FormattableString.Invariant($"İHA  ({e:F0}, {n:F0}) · {u - _scene.Terrain.HeightAt(e, n):F0} m AGL"));
            if (s.DistanceToTargetM is { } d) lines.Add(FormattableString.Invariant($"hedefe {d:F0} m") + (s.Arrived ? " · vardı" : "") + (s.HoverStable ? " · askıda sabit" : ""));
            if (s.LinkRestoreTimeS is { } restore) lines.Add(FormattableString.Invariant($"link geri gelme süresi {restore:F1} s"));
        }
        else if (_sim.IsReachable(now)) lines.Add("bağlı · simülasyon duraklatılmış");
        else lines.Add("yanıt yok · RelaySim.App açık mı?");
        if (_sim.RoundTrip is { } rtt) lines.Add(FormattableString.Invariant($"ping {rtt.TotalMilliseconds:F1} ms · alınan {_sim.Received}"));
        SimText.Text = string.Join("\n", lines);
    }

    private static string PhaseName(string phase) => phase switch
    {
        "standby" => "beklemede (drone A aracında)",
        "launch_pending" => "link zayıf, kalkış bekleniyor",
        "airborne" => "havada",
        "returning" => "eve dönüyor",
        _ => phase,
    };

    private void RefreshSimLinks()
    {
        SimLinkRows.Children.Clear();
        var now = DateTime.UtcNow;
        if (_sim?.LastTable is not { } t || _sim.LastTableUtc is not { } at || now - at > TimeSpan.FromSeconds(3))
        {
            SimLinkRows.Children.Add(new TextBlock { Text = _sim is null ? "simülasyona bağlı değil" : "kanal tablosu gelmiyor", Foreground = NodeCard.Muted });
            return;
        }
        foreach (var l in t.Links)
        {
            var brush = l.MarginDb >= 10 ? NodeCard.Good : l.MarginDb >= 0 ? NodeCard.Warn : NodeCard.Bad;
            string name = l.Link switch { "AB" => "A–B", "AR" => "A–Röle", "RB" => "Röle–B", _ => l.Link };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
            row.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = brush, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                Text = FormattableString.Invariant($"{name,-7} {l.RssiDbm,7:F1} dBm  marj {l.MarginDb,5:F1} dB  {(l.Los ? "LOS " : "NLOS")} {l.Buildings} bina"),
            });
            SimLinkRows.Children.Add(row);
        }
    }

    // ------------------------------------------------------------------ map overlay

    private void RefreshMap()
    {
        if (_advisor is null || _scene is null) return;
        var now = DateTime.UtcNow;
        bool command = CommandRole;
        bool simLive = command && _sim is not null && _sim.IsAlive(now);
        var state = simLive ? _sim!.LastState : null;
        var (a, b) = NodeLocator.Resolve(_advisor, _session, state, simLive ? _sim!.LastStateUtc : null, now);

        var markers = new List<MapMarker>();
        var links = new List<MapLink>();

        // Relay / UAV: the simulation's vehicle, else the relay's own GPS fix.
        Vec3? relay = null;
        if (state?.Position is { E: { } e, N: { } n, U: { } u })
        {
            relay = new Vec3(e, n, u);
            double agl = u - _scene.Terrain.HeightAt(e, n);
            markers.Add(new MapMarker(MarkerKind.Uav, relay.Value, FormattableString.Invariant($"İHA {agl:F0} m"), HeadingDeg: state.YawDeg));
        }
        else if (_session.Node(NodeId.Relay) is { Last: { GpsFix: true } rt, LastSeenUtc: { } seen } && now - seen <= NodeLocator.GpsFresh)
        {
            // GPS altitude is MSL; the scene's "up" is relative to the origin altitude.
            var p = _advisor.FromGps(rt.Latitude, rt.Longitude);
            double ground = _scene.Terrain.HeightAt(p.X, p.Y);
            double up = System.Math.Max(ground, rt.AltitudeM - _scene.Geo.OriginAlt);
            relay = new Vec3(p.X, p.Y, up);
            markers.Add(new MapMarker(MarkerKind.Uav, relay.Value, FormattableString.Invariant($"Röle (GPS) {up - ground:F0} m")));
        }

        // Links: the simulation's channel table (margins), else the connected node's link table (states).
        if (simLive && _sim!.LastTable is { } table && relay is { } r)
        {
            bool airborne = r.Z - _scene.Terrain.HeightAt(r.X, r.Y) > 5;
            foreach (var l in table.Links)
            {
                if (l.Link == "AB") links.Add(new MapLink(a.Position, b.Position, l.MarginDb));
                else if (airborne && l.Link == "AR") links.Add(new MapLink(a.Position, r, l.MarginDb));
                else if (airborne && l.Link == "RB") links.Add(new MapLink(r, b.Position, l.MarginDb));
            }
        }
        else if (_session.Links is { } lt)
        {
            Vec3? Pos(byte id) => id switch { NodeId.NodeA => a.Position, NodeId.NodeB => b.Position, NodeId.Relay => relay, _ => null };
            foreach (var l in lt.Links)
                if (Pos(l.From) is { } from && Pos(l.To) is { } to)
                    links.Add(new MapLink(from, to, null, l.State));
        }

        // FR4 result (command role): dashed planned links and the two candidate points.
        if (command && _advice is not null)
        {
            if (_advice.Accessible is { } g)
                markers.Add(new MapMarker(MarkerKind.Accessible, g.Position, g.Label ?? "yerden erişilebilir"));
            if (_advice.Aerial is { } t)
            {
                links.Add(new MapLink(a.Position, t.Position, null, Planned: true));
                links.Add(new MapLink(t.Position, b.Position, null, Planned: true));
                double agl = t.Position.Z - _scene.Terrain.HeightAt(t.Position.X, t.Position.Y);
                // With the UAV on the target, its own label says so; two labels would overlap.
                bool uavThere = relay is { } rp && System.Math.Abs(rp.X - t.Position.X) < 20 && System.Math.Abs(rp.Y - t.Position.Y) < 20;
                markers.Add(new MapMarker(MarkerKind.Target, t.Position, uavThere ? "" :
                    FormattableString.Invariant($"FR4 hedef {agl:F0} m · {System.Math.Min(t.LinkA.MarginDb, t.LinkB.MarginDb):F0} dB") + (_adviceSent ? " ✓" : "")));
                if (uavThere && markers.FindIndex(m => m.Kind == MarkerKind.Uav) is var ui and >= 0)
                    markers[ui] = markers[ui] with { Label = markers[ui].Label + " · FR4 hedefinde" };
            }
        }

        markers.Add(new MapMarker(MarkerKind.NodeA, a.Position, $"Node A · {NodeLocator.Describe(a.Source)}", a.Source == PositionSource.SceneDefault));
        markers.Add(new MapMarker(MarkerKind.NodeB, b.Position, $"Node B · {NodeLocator.Describe(b.Source)}", b.Source == PositionSource.SceneDefault));
        Map.SetOverlay(markers, links, simLive ? _trail.ToArray() : []);
    }

    // ------------------------------------------------------------------ role and buttons

    private void UpdateMissionUi()
    {
        bool command = CommandRole;
        var vis = command ? Visibility.Visible : Visibility.Collapsed;
        RelayGroup.Visibility = vis;
        SimGroup.Visibility = vis;
        SimLinksTitle.Visibility = vis;
        SimLinkRows.Visibility = vis;
        if (!command && _sim is not null) StopSim("saha rolünde simülasyon bağlantısı yok");
        else if (command && _simWanted && _sim is null && IsLoaded) StartSim();   // back from the field role

        bool ready = _advisor is not null;
        PlanButton.IsEnabled = ready && !_planning;
        PlanButton.Content = _planning ? "Hesaplanıyor…" : "Hesapla";
        SendTargetButton.IsEnabled = _sim is not null && _advice?.Aerial is not null && !_planning;
        SimConnectButton.Content = _sim is null ? "Bağlan" : "Bağlantıyı kes";
        MissionButton.IsEnabled = _sim is not null && ready && !_planning;
        SimPauseButton.IsEnabled = _sim is not null;
        SendNodesButton.IsEnabled = _sim is not null && ready;
        RefreshSimText(DateTime.UtcNow);
        RefreshSimLinks();
    }
}
