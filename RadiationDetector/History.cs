using System.Buffers.Binary;

namespace RadiationDetector;

internal readonly record struct StoredCount(DateTime DeviceTime, int Seconds, long Count, int Address);

internal sealed class History
{
    public const int Capacity = 65536;
    internal const int Page = 4096;
    private readonly byte[] flash = new byte[Capacity];
    private readonly int[] lengths = new int[Capacity / Page];
    private int cursor;

    public int Used => lengths.Sum();
    public int Received { get; private set; }
    public bool Complete => Received == Used;
    public string Layout => string.Join(',', lengths);

    internal static byte[] ReadBlock(Stream wire, int address, int size)
    {
        if (address < 0 || size is < 1 or > 4096 || address > Capacity - size)
            throw new ArgumentOutOfRangeException(nameof(address));
        Span<byte> request = stackalloc byte[] { 60, 83, 80, 73, 82, 0, 0, 0, 0, 0, 62, 62 };
        BinaryPrimitives.WriteUInt16BigEndian(request[6..], (ushort)address);
        BinaryPrimitives.WriteUInt16BigEndian(request[8..], (ushort)size);
        wire.Write(request);
        // Verified on Re 4.62: SPIR includes the byte after the requested range.
        var bytes = new byte[size + 1];
        wire.ReadExactly(bytes);
        return bytes[..size];
    }

    // Erased flash reads FF. Probe the beginning of each sector, then find its
    // trailing erased space. Avoid downloading 64 KiB of empty flash at 2400 bps.
    public void Survey(Func<int, int, byte[]> read, CancellationToken stop)
    {
        const int probe = 16;
        for (int i = 0; i < lengths.Length; i++)
        {
            int start = i * Page;
            byte[] Read(int offset)
            {
                stop.ThrowIfCancellationRequested();
                return read(start + offset, probe);
            }

            var first = Read(0);
            if (Empty(first) && Empty(Read(Page - probe))) continue;
            if (!Empty(Read(Page - probe)))
            {
                lengths[i] = Page;
                continue;
            }
            int lo = 0, hi = Page - probe;
            while (hi - lo > probe)
            {
                int mid = (lo + hi) / (2 * probe) * probe;
                if (Empty(Read(mid))) hi = mid;
                else lo = mid;
            }
            var last = Read(lo);
            lengths[i] = lo + Array.FindLastIndex(last, b => b != 0xff) + 1;
        }

        static bool Empty(byte[] data) => data.All(b => b == 0xff);
    }

    public void DownloadNext(Func<int, int, byte[]> read, int maxSize)
    {
        if (Complete) return;
        while (cursor % Page >= lengths[cursor / Page]) cursor = (cursor / Page + 1) * Page;
        int size = Math.Min(maxSize, lengths[cursor / Page] - cursor % Page);
        read(cursor, size).CopyTo(flash, cursor);
        cursor += size;
        Received += size;
    }

    public IEnumerable<StoredCount> Records()
    {
        if (!Complete) throw new InvalidOperationException("History download is incomplete.");
        // Start after a gap so data split across address zero stays together. Decode
        // only contiguous bytes actually downloaded, never padding between sectors.
        int first = Array.FindLastIndex(lengths, size => size < Page) + 1;
        using var run = new MemoryStream(Capacity);
        int start = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            int page = (first + i) % lengths.Length;
            if (run.Length == 0) start = page * Page;
            run.Write(flash, page * Page, lengths[page]);
            if (lengths[page] == Page && i + 1 < lengths.Length) continue;
            foreach (var record in Parse(run.ToArray(), start)) yield return record;
            run.SetLength(0);
        }
    }

    internal static IEnumerable<StoredCount> Parse(byte[] bytes, int start = 0)
    {
        DateTime time = default;
        int interval = 0;
        for (int i = 0; i < bytes.Length;)
        {
            int address = (i + start) % Capacity;
            long count = bytes[i++];
            if (count == 0x55 && i < bytes.Length && bytes[i] == 0xaa)
            {
                if (i + 1 >= bytes.Length) yield break;
                int type = bytes[i + 1];
                i += 2;
                if (type == 0)
                {
                    interval = 0;
                    if (i + 9 > bytes.Length) yield break;
                    if (bytes[i + 6] != 0x55 || bytes[i + 7] != 0xaa ||
                        !Gmc300.TryDate(bytes.AsSpan(i, 6), out time)) continue;
                    interval = bytes[i + 8] switch { 1 => 1, 2 => 60, 3 => 3600, _ => 0 };
                    i += 9;
                    continue;
                }
                if (type == 4)
                {
                    if (i >= bytes.Length) yield break;
                    int length = bytes[i++];
                    if (length > 16) { interval = 0; continue; }
                    i += length;
                    continue;
                }
                if (type is < 1 or > 3) { interval = 0; continue; }
                if (i + type + 1 > bytes.Length) yield break;
                count = 0;
                for (int j = 0; j <= type; j++) count = (count << 8) | bytes[i++];
            }
            else if (count == 0xff && i + 2 < bytes.Length && bytes[i] == 0xff &&
                     bytes[i + 1] == 0xff && bytes[i + 2] == 0xff)
            {
                interval = 0;
            }
            if (interval == 0) continue;
            yield return new StoredCount(time, interval, count, address);
            time = time.AddSeconds(interval);
        }
    }
}
