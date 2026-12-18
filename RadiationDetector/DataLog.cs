using Microsoft.Data.Sqlite;
using System.Globalization;

namespace RadiationDetector;

internal sealed class DataLog : IDisposable
{
    public static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RadiationDetector");
    private readonly SqliteConnection db;

    public DataLog(string? path = null)
    {
        if (path == null)
        {
            Directory.CreateDirectory(Folder);
            path = Path.Combine(Folder, "readings.sqlite3");
        }
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        db.Open();
        using var setup = db.CreateCommand();
        setup.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS readings(
                utc_second INTEGER PRIMARY KEY, source TEXT NOT NULL, interval_s INTEGER NOT NULL,
                cpm INTEGER, cps INTEGER, usv_h REAL, device_time TEXT);
            CREATE TABLE IF NOT EXISTS imported(
                device_time INTEGER, address INTEGER, PRIMARY KEY(device_time,address));
            CREATE TABLE IF NOT EXISTS clock_changes(
                device_time INTEGER, offset_s INTEGER, layout TEXT);
            """;
        setup.ExecuteNonQuery();
    }

    public void Dispose() => db.Dispose();

    public void Save(Reading reading)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO readings VALUES($utc,'live',1,$cpm,$cps,$rate,NULL)
            """;
        cmd.Parameters.AddWithValue("$utc", new DateTimeOffset(reading.Time).ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$cpm", reading.Cpm);
        cmd.Parameters.AddWithValue("$cps", reading.Cps);
        cmd.Parameters.AddWithValue("$rate", reading.DoseRate is decimal value ? (double)value : DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    // Preserve the old time basis even if a download is interrupted after a clock change.
    public void RememberClock(DateTime oldTime, long offset, string layout)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO clock_changes VALUES($time,$offset,$layout)";
        cmd.Parameters.AddWithValue("$time", oldTime.Ticks);
        cmd.Parameters.AddWithValue("$offset", offset);
        cmd.Parameters.AddWithValue("$layout", layout);
        cmd.ExecuteNonQuery();
    }

    public int Import(IEnumerable<StoredCount> records, long offset, DateTimeOffset connected)
    {
        var changes = new List<(long Time, long Offset, int[] Lengths)>();
        const int pageCount = History.Capacity / History.Page;
        const long maxOffsetSeconds = 100L * 366 * 24 * 60 * 60; // Two-digit detector year.
        using (var query = db.CreateCommand())
        {
            query.CommandText = "SELECT device_time,offset_s,layout FROM clock_changes ORDER BY rowid";
            using var results = query.ExecuteReader();
            while (results.Read())
            {
                // Ignore malformed clock snapshots without interrupting live logging.
                if (results.GetValue(0) is not long time || results.GetValue(1) is not long offsetSeconds ||
                    results.GetValue(2) is not string layout || layout.Length > pageCount * 5 ||
                    time < 0 || time > DateTime.MaxValue.Ticks ||
                    offsetSeconds is < -maxOffsetSeconds or > maxOffsetSeconds) continue;
                var fields = layout.Split(',');
                if (fields.Length != pageCount) continue;
                var lengths = new int[fields.Length];
                int i = 0;
                while (i < fields.Length &&
                       int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out lengths[i]) &&
                       lengths[i] is >= 0 and <= History.Page) i++;
                if (i == fields.Length) changes.Add((time, offsetSeconds, lengths));
            }
        }

        using var tx = db.BeginTransaction();
        using var seen = db.CreateCommand();
        seen.Transaction = tx;
        seen.CommandText = "INSERT OR IGNORE INTO imported VALUES($time,$address)";
        seen.Parameters.Add("$time", SqliteType.Integer);
        seen.Parameters.Add("$address", SqliteType.Integer);

        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT OR IGNORE INTO readings VALUES($utc,'history',$interval,$cpm,$cps,NULL,$device)
            """;
        foreach (var name in new[] { "$utc", "$interval", "$cpm", "$cps" })
            insert.Parameters.Add(name, SqliteType.Integer);
        insert.Parameters.Add("$device", SqliteType.Text);

        int added = 0;
        foreach (var entry in records)
        {
            long correction = offset;
            foreach (var change in changes)
            {
                if (entry.DeviceTime.Ticks <= change.Time &&
                    entry.Address % History.Page < change.Lengths[entry.Address / History.Page])
                {
                    correction = change.Offset;
                    break;
                }
            }
            var local = entry.DeviceTime.AddSeconds(correction);
            if (TimeZoneInfo.Local.IsInvalidTime(local)) continue;
            long utc = new DateTimeOffset(local).ToUnixTimeSeconds();
            if (utc >= connected.ToUnixTimeSeconds()) continue;

            seen.Parameters["$time"].Value = entry.DeviceTime.Ticks;
            seen.Parameters["$address"].Value = entry.Address;
            if (seen.ExecuteNonQuery() == 0) continue;

            insert.Parameters["$utc"].Value = utc;
            insert.Parameters["$interval"].Value = entry.Seconds;
            insert.Parameters["$cpm"].Value = entry.Seconds == 1 ? DBNull.Value : entry.Count;
            insert.Parameters["$cps"].Value = entry.Seconds == 1 ? entry.Count : DBNull.Value;
            insert.Parameters["$device"].Value = entry.DeviceTime.ToString("s", CultureInfo.InvariantCulture);
            added += insert.ExecuteNonQuery();
        }
        tx.Commit();
        return added;
    }

    public static string Export()
    {
        using var log = new DataLog();
        using var query = log.db.CreateCommand();
        query.CommandText = """
            SELECT datetime(utc_second,'unixepoch'),source,interval_s,cpm,cps,usv_h,device_time
            FROM readings ORDER BY utc_second
            """;
        using var rows = query.ExecuteReader();
        string path = Path.Combine(Folder, $"Readings-{DateTime.Now:yyyyMMdd-HHmmss-fff}.csv");
        using var output = new StreamWriter(path);
        output.WriteLine("timestamp_utc,source,interval_s,cpm,cps,usv_h,device_local_time");
        while (rows.Read())
            output.WriteLine(string.Join(",", Enumerable.Range(0, rows.FieldCount)
                .Select(i => Convert.ToString(rows.GetValue(i), CultureInfo.InvariantCulture))));
        return path;
    }
}
