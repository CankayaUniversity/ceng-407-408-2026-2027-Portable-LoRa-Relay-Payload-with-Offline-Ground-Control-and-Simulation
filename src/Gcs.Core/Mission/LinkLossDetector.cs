using Gcs.Core.Serial;

namespace Gcs.Core.Mission;

/// <summary>
/// Decides when the direct A–B link counts as lost, so FR4 runs once per outage. Two sources:
/// Node A's LINK_LOST / LINK_RESTORED alerts (field mode), and the A–B margin in the
/// simulation's channel table (HIL bench mode), averaged like the simulation does it: lost below
/// the launch margin, restored above the return margin.
/// </summary>
public sealed class LinkLossDetector(double launchMarginDb = 10, double returnMarginDb = 15, double averageS = 5)
{
    private readonly Queue<(double T, double Margin)> _history = new();
    private double _sum;
    private double _lastT = double.NegativeInfinity;

    public bool Lost { get; private set; }
    public double? AverageMarginDb { get; private set; }

    public event Action<string>? LinkLost;
    public event Action<string>? LinkRestored;

    /// <summary>A–B margin from a channel table at simulation time <paramref name="simTime"/>.</summary>
    public void OnSimMargin(double simTime, double marginDb)
    {
        if (simTime < _lastT)
        {
            // The simulation was reset: old samples no longer apply.
            _history.Clear();
            _sum = 0;
            Set(false, "simülasyon sıfırlandı");
        }
        _lastT = simTime;
        _history.Enqueue((simTime, marginDb));
        _sum += marginDb;
        while (_history.Count > 1 && simTime - _history.Peek().T > averageS)
            _sum -= _history.Dequeue().Margin;
        double avg = _sum / _history.Count;
        AverageMarginDb = avg;

        if (!Lost && avg < launchMarginDb)
            Set(true, FormattableString.Invariant($"simülasyonda A–B ortalama marjı {avg:F1} dB < {launchMarginDb:F0} dB"));
        else if (Lost && avg >= returnMarginDb)
            Set(false, FormattableString.Invariant($"simülasyonda A–B ortalama marjı {avg:F1} dB ≥ {returnMarginDb:F0} dB"));
    }

    /// <summary>An ALERT frame from Node A.</summary>
    public void OnNodeAlert(Alert alert)
    {
        bool ab = (alert.Node, alert.Value) is (NodeId.NodeA, NodeId.NodeB) or (NodeId.NodeB, NodeId.NodeA);
        if (!ab) return;
        if (alert.Code == AlertCode.LinkLost) Set(true, "Node A: A–B linki koptu");
        else if (alert.Code == AlertCode.LinkRestored) Set(false, "Node A: A–B linki geri geldi");
    }

    private void Set(bool lost, string reason)
    {
        if (lost == Lost) return;
        Lost = lost;
        if (lost) LinkLost?.Invoke(reason);
        else LinkRestored?.Invoke(reason);
    }
}
