using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Ports;
using System.Text;

namespace RadiationDetector;

internal readonly record struct Reading(TimeSpan Elapsed, DateTime Time, int Cpm, int Cps, Calibration? Calibration)
{
    public decimal? DoseRate => Calibration?.ConvertCpm(Cpm);
}

internal sealed class Calibration
{
    private readonly (int Cpm, decimal Rate)[] points = new (int, decimal)[3];
    private Calibration() { }

    public static Calibration? Decode(ReadOnlySpan<byte> config)
    {
        // GMC-300Re 4.62 stores big-endian CPM and little-endian IEEE 754 µSv/h.
        if (config.Length != 256) return null;
        var calibration = new Calibration();
        int lastCpm = 0;
        decimal lastRate = 0;
        for (int i = 0; i < calibration.points.Length; i++)
        {
            var pair = config.Slice(8 + i * 6, 6);
            int cpm = BinaryPrimitives.ReadUInt16BigEndian(pair);
            float rate = BinaryPrimitives.ReadSingleLittleEndian(pair[2..]);
            if (cpm <= lastCpm || !float.IsFinite(rate) || rate <= 0 || rate > 65535f)
                return null;
            // Decimal conversion removes binary float noise from the detector's display values.
            decimal value = (decimal)rate;
            if (value <= lastRate) return null;
            calibration.points[i] = (cpm, value);
            lastCpm = cpm;
            lastRate = value;
        }
        return calibration;
    }

    public decimal ConvertCpm(int cpm)
    {
        // Start at the origin. Above the last point, extend the final segment.
        (int Cpm, decimal Rate) lower = (0, 0);
        foreach (var upper in points)
        {
            if (cpm <= upper.Cpm || upper == points[^1])
                return lower.Rate + (upper.Rate - lower.Rate) * (cpm - lower.Cpm) / (upper.Cpm - lower.Cpm);
            lower = upper;
        }
        throw new InvalidOperationException();
    }

    public override string ToString() => string.Join("\n",
        points.Select(p => $"{p.Cpm} CPM → {p.Rate:0.00##} µSv/h"));
}

internal sealed record PortSettings(string Port = "COM7", int Baud = 2400)
{
    public static readonly int[] Rates = [1200, 2400, 4800, 9600, 14400, 19200, 28800, 38400, 57600, 115200];
    public bool Valid => Port != null && System.Text.RegularExpressions.Regex.IsMatch(Port, @"\ACOM[1-9][0-9]{0,3}\z")
        && Rates.Contains(Baud);
    private static readonly string FileName = Path.Combine(DataLog.Folder, "connection.json");

    public static PortSettings Load()
    {
        try
        {
            var saved = System.Text.Json.JsonSerializer.Deserialize<PortSettings>(File.ReadAllText(FileName));
            if (saved?.Valid == true) return saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return new PortSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(DataLog.Folder);
        File.WriteAllText(FileName, System.Text.Json.JsonSerializer.Serialize(this));
    }
}

internal static class Gmc300
{
    // This model returns a 14-byte ID, then big-endian binary replies without line endings.
    internal static string ReadVersion(Stream wire)
    {
        wire.Write("<GETVER>>"u8);
        Span<byte> id = stackalloc byte[14];
        wire.ReadExactly(id);
        if (!id.StartsWith("GMC-300Re "u8) || id[11] != '.' ||
            !char.IsAsciiDigit((char)id[10]) || !char.IsAsciiDigit((char)id[12]) ||
            !char.IsAsciiDigit((char)id[13]))
            throw new InvalidDataException("Unexpected device. Check the model and baud rate.");

        return Encoding.ASCII.GetString(id[10..]);
    }

    internal static Calibration? ReadCalibration(Stream wire)
    {
        wire.Write("<GETCFG>>"u8);
        Span<byte> config = stackalloc byte[256];
        wire.ReadExactly(config);
        return Calibration.Decode(config);
    }

    private static int Query(Stream wire, ReadOnlySpan<byte> command)
    {
        wire.Write(command);
        Span<byte> response = stackalloc byte[2];
        wire.ReadExactly(response);
        return BinaryPrimitives.ReadUInt16BigEndian(response);
    }

    internal static (int Cpm, int Cps) ReadCounts(Stream wire)
    {
        int cpm = Query(wire, "<GETCPM>>"u8);
        // Only CPS reserves the two high bits. Re 4.62 returns 80 01 for 1 CPS.
        int cps = Query(wire, "<GETCPS>>"u8) & 0x3FFF;
        return (cpm, cps);
    }

    internal static bool TryDate(ReadOnlySpan<byte> bytes, out DateTime date)
    {
        date = default;
        if (bytes.Length < 6 || bytes[0] > 99) return false;
        try
        {
            date = new DateTime(2000 + bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5]);
            return true;
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    internal static DateTime? ReadClock(Stream wire)
    {
        wire.Write("<GETDATETIME>>"u8);
        Span<byte> reply = stackalloc byte[7];
        wire.ReadExactly(reply);
        return reply[6] == 0xaa && TryDate(reply, out var time) ? time : null;
    }

    // The detector reports whole seconds. Compare the displayed times at that precision.
    internal static long ClockOffset(DateTime device, DateTime pc) =>
        pc.Ticks / TimeSpan.TicksPerSecond - device.Ticks / TimeSpan.TicksPerSecond;

    internal static bool NeedsClockUpdate(DateTime? device, DateTime pc) =>
        device.HasValue && Math.Abs(ClockOffset(device.Value, pc)) > 1;

    internal static bool UpdateClock(Stream wire, bool confirmed, DateTime? device, DateTime now)
    {
        if (!confirmed || !NeedsClockUpdate(device, now) || now.Year is < 2000 or > 2099) return false;
        wire.Write("<SETDATETIME"u8.ToArray().Concat(new byte[] {
            (byte)(now.Year - 2000), (byte)now.Month, (byte)now.Day,
            (byte)now.Hour, (byte)now.Minute, (byte)now.Second, 62, 62 }).ToArray());
        return wire.ReadByte() == 0xaa && ReadClock(wire) is DateTime check &&
            !NeedsClockUpdate(check, now);
    }

    private static bool LogError(Exception e) =>
        e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException;

    public static void Monitor(PortSettings settings, Action<string, Reading> sample,
        Action<string> offline, Action<int?, string, string> status,
        Func<DateTime, DateTime, Task<bool>> askClock, CancellationToken stop)
    {
        string port = settings.Port;
        int baud = settings.Baud;
        bool skipCalibration = false, skipHistory = false;
        while (!stop.IsCancellationRequested)
        {
            DataLog? log = null;
            try
            {
                using var serial = new SerialPort(port, baud, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = 1200,
                    WriteTimeout = 1000
                };
                serial.Open();
                serial.DiscardInBuffer();
                var wire = serial.BaseStream;
                string firmware = ReadVersion(wire);
                Calibration? calibration = null;
                if (firmware == "4.62" && !skipCalibration)
                {
                    skipCalibration = true;
                    serial.ReadTimeout = 3500;
                    calibration = ReadCalibration(wire);
                    serial.ReadTimeout = 1200;
                }
                skipCalibration = false;
                int? freeBytes = null;
                string sync = "History unavailable", clockState = "Clock unchanged";
                void Report() => status(freeBytes, log == null ? "Log unavailable" : sync, clockState);
                try { log = new DataLog(); }
                catch (Exception e) when (LogError(e)) { }

                byte[] Read(int address, int size)
                {
                    try { return History.ReadBlock(wire, address, size); }
                    catch (TimeoutException)
                    {
                        serial.DiscardInBuffer();
                        return History.ReadBlock(wire, address, size);
                    }
                }

                History? history = null;
                Task<bool>? approval = null;
                long correction = 0;
                DateTimeOffset connected = DateTimeOffset.Now;
                if (firmware == "4.62" && !skipHistory)
                {
                    skipHistory = true;
                    history = new History();
                    sync = "Checking history…";
                    Report();
                    history.Survey(Read, stop);
                    connected = DateTimeOffset.Now;
                    freeBytes = History.Capacity - history.Used;
                    var device = ReadClock(wire);
                    var pc = DateTime.Now;
                    if (device is DateTime detected)
                    {
                        correction = ClockOffset(detected, pc);
                        if (NeedsClockUpdate(detected, pc))
                        {
                            clockState = "Clock pending";
                            approval = askClock(detected, pc);
                        }
                        else clockState = "Clock in sync";
                    }
                    else
                    {
                        history = null;
                        clockState = "Clock unavailable";
                    }
                    sync = history == null ? "Invalid device time" : history.Complete ? "No history" : "Syncing history…";
                }
                else skipHistory = false;
                Report();

                var clock = Stopwatch.StartNew();
                while (!stop.IsCancellationRequested)
                {
                    var start = clock.Elapsed;
                    if (serial.BytesToRead != 0)
                        throw new InvalidDataException("Unexpected serial data. Resynchronizing.");
                    var (cpm, cps) = ReadCounts(wire);
                    var reading = new Reading(clock.Elapsed, DateTime.Now, cpm, cps, calibration);
                    sample(firmware, reading);
                    try { log?.Save(reading); }
                    catch (Exception e) when (LogError(e)) { log?.Dispose(); log = null; Report(); }

                    if (approval is { IsCompleted: true })
                    {
                        bool accepted = approval.IsCompletedSuccessfully && approval.Result;
                        approval = null;
                        clockState = "Clock unchanged";
                        if (accepted && !stop.IsCancellationRequested)
                        {
                            var before = ReadClock(wire);
                            var now = DateTime.Now;
                            if (!before.HasValue) clockState = "Clock unavailable";
                            else if (!NeedsClockUpdate(before, now)) clockState = "Clock in sync";
                            else if (UpdateClock(wire, accepted, before, now))
                            {
                                clockState = "Clock synced";
                                if (history != null)
                                {
                                    try { log?.RememberClock(before.Value, correction, history.Layout); }
                                    catch (Exception e) when (LogError(e)) { sync = "Clock offset not saved"; }
                                }
                            }
                            else clockState = "Clock unverified";
                        }
                        Report();
                    }

                    if (history != null && !history.Complete)
                    {
                        history.DownloadNext(Read, Math.Clamp(baud / 18, 48, 1024));
                        sync = $"Syncing history {100 * history.Received / history.Used}%";
                        if (history.Complete && log != null)
                        {
                            try
                            {
                                int added = log.Import(history.Records(), correction, connected);
                                sync = $"{added:N0} restored";
                            }
                            catch (Exception e) when (LogError(e)) { sync = "History import failed"; }
                        }
                        Report();
                    }
                    if (history == null || history.Complete) skipHistory = false;
                    var delay = TimeSpan.FromSeconds(1) - (clock.Elapsed - start);
                    if (delay > TimeSpan.Zero) stop.WaitHandle.WaitOne(delay);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                InvalidOperationException or TimeoutException or InvalidDataException or ArgumentException)
            {
                offline(e switch
                {
                    UnauthorizedAccessException => $"{port} is busy or unavailable. Close other serial apps.",
                    TimeoutException => $"No reply on {port}. Check power and the {baud} bps setting.",
                    InvalidDataException => e.Message,
                    _ => $"Cannot read {port}. Check the connection and serial settings."
                });
                stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(3));
            }
            finally { log?.Dispose(); }
        }
    }
}
