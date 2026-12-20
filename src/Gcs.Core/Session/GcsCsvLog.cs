using System.Globalization;
using System.Text;
using Gcs.Core.Serial;

namespace Gcs.Core.Session;

/// <summary>
/// Writes the session to CSV for the test reports: messages.csv (every send, status change and
/// received message), telemetry.csv (every TELEMETRY frame) and alerts.csv. UTF-8 with BOM so
/// Excel shows Turkish characters; invariant culture (dot decimal separator).
/// </summary>
public sealed class GcsCsvLog : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly StreamWriter _messages, _telemetry, _alerts;
    private volatile bool _disposed;

    public GcsCsvLog(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        _messages = Open("messages.csv", "time_utc,event,direction,from,to,msg_id,state,retries,rssi_dbm,snr_db,via_relay,text");
        _telemetry = Open("telemetry.csv",
            "time_utc,node,seq,uptime_s,battery_v,soc_pct,buffer_used,buffer_capacity,airtime_permille,rssi_dbm,snr_db,lat,lon,alt_m,gps_fix,crc_errors,tx_failures");
        _alerts = Open("alerts.csv", "time_utc,level,key,text");
    }

    public string Folder { get; }

    /// <summary>Connects the log to a session's events.</summary>
    public void Attach(GcsSession session)
    {
        session.ChatEvent += (e, what) => Message(e, what);
        session.TelemetryReceived += (t, time) => Telemetry(t, time);
        session.AlertRaised += Alert;
    }

    public void Message(ChatEntry e, string what) => Write(_messages,
        Time(e.Direction == ChatDirection.Incoming ? e.TimeUtc : DateTime.UtcNow), what, e.Direction.ToString().ToLowerInvariant(),
        GcsSession.ShortName(e.From), GcsSession.ShortName(e.To), e.MessageId.ToString(Inv),
        e.State?.ToString() ?? "", e.Retries.ToString(Inv),
        e.RssiDbm?.ToString("F1", Inv) ?? "", e.SnrDb?.ToString("F1", Inv) ?? "", e.ViaRelay ? "1" : "0", e.Text);

    public void Telemetry(Telemetry t, DateTime timeUtc) => Write(_telemetry,
        Time(timeUtc), GcsSession.ShortName(t.Node), t.Sequence.ToString(Inv), t.UptimeS.ToString(Inv),
        t.BatteryV.ToString("F3", Inv), t.StateOfChargePct.ToString(Inv), t.BufferUsed.ToString(Inv), t.BufferCapacity.ToString(Inv),
        t.AirtimePermille.ToString(Inv), t.RssiDbm.ToString("F1", Inv), t.SnrDb.ToString("F1", Inv),
        t.Latitude.ToString("F7", Inv), t.Longitude.ToString("F7", Inv), t.AltitudeM.ToString("F1", Inv),
        t.GpsFix ? "1" : "0", t.CrcErrors.ToString(Inv), t.TxFailures.ToString(Inv));

    public void Alert(GcsAlert a) => Write(_alerts, Time(a.TimeUtc), a.Level.ToString(), a.Key, a.Text);

    /// <summary>Closes the files. Events that arrive later (e.g. while the window closes) are ignored.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_messages) _messages.Dispose();
        lock (_telemetry) _telemetry.Dispose();
        lock (_alerts) _alerts.Dispose();
    }

    private StreamWriter Open(string name, string header)
    {
        var path = Path.Combine(Folder, name);
        bool exists = File.Exists(path) && new FileInfo(path).Length > 0;
        var w = new StreamWriter(path, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: !exists)) { AutoFlush = true };
        if (!exists) w.WriteLine(header);
        return w;
    }

    private static string Time(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", Inv);

    private void Write(StreamWriter w, params string[] fields)
    {
        lock (w)
        {
            if (_disposed) return;
            w.WriteLine(string.Join(",", fields.Select(Escape)));
        }
    }

    public static string Escape(string field) =>
        field.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + field.Replace("\"", "\"\"") + "\"" : field;
}
