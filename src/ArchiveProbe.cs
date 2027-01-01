using System.Buffers.Binary;

namespace BaleZip;

/// <summary>只读尾部预检的结果；不解压、不遍历条目、不修改源文件。</summary>
public sealed record ArchiveProbeResult(
    long FileSize,
    long EntryCount,
    long CentralDirectorySize,
    long CentralDirectoryOffset,
    bool IsZip64,
    bool IsZip)
{
    public bool IsLarge => EntryCount >= ArchiveProbe.LargeEntryThreshold;
    /// <summary>中央目录可安全一次性读入（规模在阈值内且落在文件内）。</summary>
    public bool CentralDirectoryUsable => IsZip
        && CentralDirectorySize > 0
        && CentralDirectorySize <= ArchiveProbe.MaxCentralDirectoryBytes
        && CentralDirectoryOffset >= 0
        && CentralDirectoryOffset <= FileSize
        && CentralDirectorySize <= FileSize - CentralDirectoryOffset;
}

/// <summary>
/// 只读 ZIP / ZIP64 尾部预检：仅读末尾最多 65557 字节（22 字节 EOCD + 最长 65535 字节注释），
/// 用于列包前给出规模提示、判断 ZIP64、以及为「压缩后」列定位中央目录。
/// 非 ZIP 格式（7z / tar / gz 等）返回 IsZip=false，由 7-Zip 内核正常接手。
/// 与 src/tools/7z.dll 无关，纯字节读取，失败一律降级为「不知道」，绝不抛给 UI。
/// </summary>
public static class ArchiveProbe
{
    /// <summary>超过这个条目数按大包处理（状态栏提示、批量 UI 更新等）。</summary>
    public const int LargeEntryThreshold = 20000;
    /// <summary>补「压缩后」列时允许一次性读入的中央目录上限，避免超大包内存峰值。</summary>
    public const long MaxCentralDirectoryBytes = 64L * 1024 * 1024;

    private const int TailSize = 65557;
    private const uint EocdSignature = 0x06054B50;        // PK 05 06
    private const uint Zip64EocdSignature = 0x06064B50;   // PK 06 06
    private const uint Zip64LocatorSignature = 0x07064B50;// PK 06 07

    public static ArchiveProbeResult Read(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return Read(fs);
        }
        catch
        {
            return new ArchiveProbeResult(0, 0, 0, 0, false, false);
        }
    }

    private static ArchiveProbeResult Read(Stream fs)
    {
        var len = fs.Length;
        if (len < 22) return new ArchiveProbeResult(len, 0, 0, 0, false, false);
        var tailLen = (int)Math.Min(len, TailSize);
        var tail = new byte[tailLen];
        fs.Seek(len - tailLen, SeekOrigin.Begin);
        var got = 0;
        while (got < tailLen)
        {
            var r = fs.Read(tail, got, tailLen - got);
            if (r <= 0) break;
            got += r;
        }
        if (got < 22) return new ArchiveProbeResult(len, 0, 0, 0, false, false);

        var eocd = FindLast(tail, got, EocdSignature);
        if (eocd < 0 || eocd + 22 > got)
            return new ArchiveProbeResult(len, 0, 0, 0, false, false);

        var entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10));
        var cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
        var cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));
        var isZip64 = entries == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF;

        long realEntries = entries, realCdSize = cdSize, realCdOffset = cdOffset;
        // ZIP64 EOCD: sig(4) size(8) ver(2+2) disk(4+4) entries(8+8) cdSize(8) cdOffset(8) = 56
        var z64 = FindLast(tail, got, Zip64EocdSignature);
        if (z64 >= 0 && z64 + 56 <= got)
        {
            isZip64 = true;
            realEntries = ReadInt64(tail, z64 + 32);
            realCdSize = ReadInt64(tail, z64 + 40);
            realCdOffset = ReadInt64(tail, z64 + 48);
        }
        return new ArchiveProbeResult(len, Math.Max(0, realEntries), Math.Max(0, realCdSize),
            Math.Max(0, realCdOffset), isZip64, true);
    }

    private static int FindLast(byte[] buf, int len, uint sig)
    {
        var b0 = (byte)sig;
        var b1 = (byte)(sig >> 8);
        var b2 = (byte)(sig >> 16);
        var b3 = (byte)(sig >> 24);
        for (var i = len - 4; i >= 0; i--)
            if (buf[i] == b0 && buf[i + 1] == b1 && buf[i + 2] == b2 && buf[i + 3] == b3)
                return i;
        return -1;
    }

    private static long ReadInt64(byte[] buf, int offset)
    {
        var v = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(offset));
        return v > long.MaxValue ? long.MaxValue : (long)v;
    }

    /// <summary>自检：用合成的小夹具覆盖标准 ZIP / ZIP64 / 非 ZIP / 越界目录四条路径。</summary>
    public static string SelfTest()
    {
        var root = Path.Combine(Path.GetTempPath(), "BaleZip-ProbeSelfTest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var std = Path.Combine(root, "standard.zip");
            File.WriteAllBytes(std, BuildStandardZip());
            var standard = Read(std);

            var z64 = Path.Combine(root, "zip64.zip");
            File.WriteAllBytes(z64, BuildZip64(55732, 3898, 100));
            var zip64 = Read(z64);

            var notZip = Path.Combine(root, "plain.bin");
            File.WriteAllBytes(notZip, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12,
                13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24 });
            var plain = Read(notZip);

            var huge = Path.Combine(root, "huge-cd.zip");
            File.WriteAllBytes(huge, BuildZip64(3, 128L * 1024 * 1024, 0));
            var unusable = Read(huge);

            return string.Join(Environment.NewLine,
                $"archive-probe standard-zip: is-zip={standard.IsZip} zip64={standard.IsZip64} entries={standard.EntryCount}",
                $"archive-probe zip64: is-zip={zip64.IsZip} zip64={zip64.IsZip64} entries={zip64.EntryCount} cd-size={zip64.CentralDirectorySize} cd-offset={zip64.CentralDirectoryOffset}",
                $"archive-probe large-threshold: large={zip64.IsLarge} usable={zip64.CentralDirectoryUsable}",
                $"archive-probe non-zip: is-zip={plain.IsZip} entries={plain.EntryCount}",
                $"archive-probe oversized-cd: usable={unusable.CentralDirectoryUsable}");
        }
        catch (Exception ex)
        {
            return "archive-probe EXCEPTION: " + ex.Message;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }

    /// <summary>200 字节标准 ZIP 尾部：EOCD 指向文件内的 100 字节中央目录。</summary>
    private static byte[] BuildStandardZip()
    {
        var buf = new byte[200];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(178), EocdSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(188), 2);   // entries this disk
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(190), 2);   // total entries
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(192), 100); // cd size
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(196), 50);  // cd offset
        return buf;
    }

    /// <summary>4096 字节 ZIP64 夹具：ZIP64 EOCD + locator + 占位 EOCD 依次排在文件尾。</summary>
    private static byte[] BuildZip64(int entryCount, long cdSize, long cdOffset)
    {
        var buf = new byte[4096];
        const int eocd = 4096 - 22;     // classic EOCD ends exactly at EOF
        const int loc = eocd - 20;      // ZIP64 locator
        const int z64 = loc - 56;       // ZIP64 EOCD
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(z64), Zip64EocdSignature);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 4), 44);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(z64 + 12), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(z64 + 14), 45);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 24), (ulong)entryCount);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 32), (ulong)entryCount);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 40), (ulong)cdSize);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 48), (ulong)cdOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(loc), Zip64LocatorSignature);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(loc + 8), (ulong)z64);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(loc + 16), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(eocd), EocdSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(eocd + 8), (ushort)Math.Min(entryCount, 0xFFFE));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(eocd + 10), (ushort)Math.Min(entryCount, 0xFFFE));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(eocd + 12), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(eocd + 16), 0xFFFFFFFF);
        return buf;
    }
}
