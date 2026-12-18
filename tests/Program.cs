using RadiationDetector;
using System.Text;

// Replay replies one byte at a time. No real port is opened by these tests.
using var wire = new ReplyStream([.. "GMC-300Re 4.62"u8, 0, 20, 0x80, 1]);
Check(Gmc300.ReadVersion(wire) == "4.62", "version");
Check(Gmc300.ReadCounts(wire) == (20, 1), "captured sample");
Check(wire.Requests == "<GETVER>><GETCPM>><GETCPS>>", "read-only command framing");
Check(Gmc300.ReadCounts(new ReplyStream([0, 0, 0x80, 0])) == (0, 0), "zero counts");
Check(Gmc300.ReadCounts(new ReplyStream([0xC1, 2, 0xC1, 2])) == (49410, 258), "high bits and byte order");
Throws<InvalidDataException>(() => Gmc300.ReadVersion(new ReplyStream("GMC-500Re 4.62"u8.ToArray())));
Throws<EndOfStreamException>(() => Gmc300.ReadCounts(new ReplyStream([0, 20, 0x80])));
byte[] config = new byte[256];
Convert.FromHexString("003C14AEC73E00F014AEC73F03E80000D040").CopyTo(config, 8);
var cfg = new ReplyStream(config);
var calibration = Gmc300.ReadCalibration(cfg)!;
Check(cfg.Requests == "<GETCFG>>" && cfg.Position == 256, "configuration framing");
Check(calibration.ConvertCpm(0) == 0 && calibration.ConvertCpm(17) == 0.1105m &&
      calibration.ConvertCpm(240) == 1.56m && calibration.ConvertCpm(1200) == 7.8m, "device calibration");
BitConverter.GetBytes(2f).CopyTo(config, 16);
Check(Calibration.Decode(config)!.ConvertCpm(150) == 1.195m, "interpolation");
config[15] = 0;
Check(Calibration.Decode(config) == null, "invalid calibration");
Check(new PortSettings().Valid && new PortSettings("COM12", 115200).Valid &&
      !new PortSettings("file").Valid && !new PortSettings("COM7\n").Valid &&
      !new PortSettings("COM7", 0).Valid, "serial settings");

var date = new DateTime(2026, 12, 17, 12, 10, 5);
var rtc = new ReplyStream([0xaa,26,12,17,12,10,5,0xaa]);
foreach (int drift in new[] { -2, -1, 0, 1, 2 })
{
    var device = date.AddSeconds(drift);
    var pc = date.AddMilliseconds(999);
    Check(Gmc300.NeedsClockUpdate(device, pc) == (Math.Abs(drift) > 1), $"clock threshold {drift}");
    if (Math.Abs(drift) <= 1)
        Check(!Gmc300.UpdateClock(rtc, true, device, pc) && rtc.Requests == "", "recheck after approval");
}
Check(!Gmc300.NeedsClockUpdate(null, date) && !Gmc300.UpdateClock(rtc, true, null, date) &&
      rtc.Requests == "", "unreadable clock");
Check(!Gmc300.UpdateClock(rtc, false, date.AddSeconds(2), date) && rtc.Requests == "", "no write when declined");
Check(Gmc300.UpdateClock(rtc, true, date.AddSeconds(-2), date) &&
      rtc.Requests == "<SETDATETIME\u001a\f\u0011\f\n\u0005>><GETDATETIME>>", "confirmed clock and readback");
var block = new ReplyStream([1,2,3,4,0,20,0x80,1]);
Check(History.ReadBlock(block, 4096, 3).SequenceEqual(new byte[]{1,2,3})
    && Gmc300.ReadCounts(block) == (20,1), "discard trailing SPIR byte");
byte[] header = [0x55,0xaa,0,26,12,17,12,10,5,0x55,0xaa,1];
byte[] bytes = [..header, ..header, 1,0,0x55,0xaa,1,1,2,0x55,0xaa,4,2,65,66,3];
var flash = Enumerable.Repeat((byte)0xff,History.Capacity).ToArray();
bytes.CopyTo(flash, 0);
byte[] Read(int address, int size) => flash[address..(address+size)];
var history = new History();
history.Survey(Read, default);
while (!history.Complete) history.DownloadNext(Read, 5);
var records = history.Records().ToArray();
Check(history.Used == bytes.Length && records.Length == 4 && records[2].Count == 258 &&
      records[3].DeviceTime == date.AddSeconds(3), "flash scan, duplicate headers, note, extended count");
Check(!History.Parse([..header,0x55,0xaa,1,0]).Any(), "truncated count");
StoredCount[] Download(byte[] image)
{
    var snapshot = new History();
    byte[] Block(int address, int size) => image[address..(address + size)];
    snapshot.Survey(Block, default);
    while (!snapshot.Complete) snapshot.DownloadNext(Block, 133);
    return snapshot.Records().ToArray();
}
var sparse = Enumerable.Repeat((byte)0xff, History.Capacity).ToArray();
byte[] partial = [..header, 7, 0x55, 0xaa, 1, 0];
partial.CopyTo(sparse, 0);
byte[] next = [..header, 9];
next.CopyTo(sparse, 8192);
Check(Download(sparse).Select(r => r.Count).SequenceEqual(new long[] { 7, 9 }),
    "erased space cannot supply missing count bytes");
Array.Fill(sparse, (byte)0xff);
header[..6].CopyTo(sparse, History.Capacity - 6);
header[6..].CopyTo(sparse, 0);
sparse[6] = 3;
var wrapped = Download(sparse).Single();
Check(wrapped.Count == 3 && wrapped.Address == 6, "timestamp split across ring boundary");
header[^1] = 2;
Check(History.Parse([..header,10,14]).Last().DeviceTime == date.AddMinutes(1), "minute records");

using (var db = new DataLog(":memory:"))
{
    var now = new DateTimeOffset(date.AddMinutes(1));
    db.RememberClock(now.DateTime, long.MaxValue, history.Layout);
    db.RememberClock(now.DateTime, 0, "corrupt");
    db.RememberClock(now.DateTime, 0, "16");
    db.Save(new Reading(TimeSpan.Zero, date, 17, 2, calibration));
    Check(db.Import(records, 0, now) == 3, "backfill skips occupied seconds");
    Check(db.Import(records, 1, now) == 0, "repeated sync deduplicates raw timestamps");
    db.RememberClock(date.AddSeconds(30), -60, history.Layout);
    Check(db.Import([new StoredCount(date.AddSeconds(20),1,5,20)], 0,
        new DateTimeOffset(date)) == 1, "clock change preserves earlier time basis");
}
Console.WriteLine("All protocol, calibration, history and log checks passed.");

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception($"Failed {name}");
}

static void Throws<T>(Action run) where T : Exception
{
    try { run(); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}");
}

sealed class ReplyStream(byte[] response) : MemoryStream(response)
{
    public string Requests { get; private set; } = "";
    public override void Write(ReadOnlySpan<byte> buffer) => Requests += Encoding.ASCII.GetString(buffer);
    public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1)]);
}
