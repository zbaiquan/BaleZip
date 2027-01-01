using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace BaleZip;

/// <summary>
/// ZIP / ZIP64 快速通道：只读中央目录列出条目，并用 .NET 自带的 ZipArchive 提取选中条目。
///
/// 为什么需要它：SevenZipSharp 的 GetArchiveInfo 会对每个条目调用 11 次 COM GetProperty
/// （Path / 3 个时间 / Size / Attributes / IsDirectory / Encrypted / Crc / Comment / Method），
/// 而且 ArchiveFileData、ExtractFiles、Check、ExtractFile 全都会先触发它。5.5 万条目的包
/// 就是 60 多万次跨进程 COM 调用，列包几分钟、预览几十秒，整机随之卡顿。
/// ZIP 的中央目录本来就在文件末尾、一次 9 MiB 顺序读即可拿全所有元数据，
/// 所以列包这件事不必惊动 7z.dll；解压 / CRC / 7z 等真要读数据的操作仍由内核负责。
///
/// 只在「标准 ZIP / ZIP64、无密码、中央目录完整且不超过 64 MiB、条目方法为 Store / Deflate、
/// 未加密、非多卷」时接管；任何异常或不确定情形一律返回 null 交回内核，不修改源文件。
/// </summary>
public static class ZipFastReader
{
    private const uint CentralHeaderSignature = 0x02014B50; // PK 01 02

    private sealed record DirEntry(
        string Path,
        long Size,
        long PackedSize,
        long LocalOffset,
        ushort Method,
        ushort Flags,
        uint Crc,
        uint ExternalAttributes,
        uint DosTime,
        bool Encrypted,
        bool IsFolder,
        bool IsReparsePoint);

    /// <summary>只读解析中央目录；不完整 / ZIP64 extra 缺失 / 多卷时返回 null 交给内核。</summary>
    private static List<DirEntry>? ReadDirectory(string path, ArchiveProbeResult probe, CancellationToken ct)
    {
        if (!probe.IsZip || !probe.CentralDirectoryUsable) return null;
        if (probe.EntryCount > int.MaxValue) return null;
        var cd = new byte[(int)probe.CentralDirectorySize];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                   1 << 16, FileOptions.SequentialScan))
        {
            fs.Seek(probe.CentralDirectoryOffset, SeekOrigin.Begin);
            fs.ReadExactly(cd);
        }

        var result = new List<DirEntry>((int)Math.Min(probe.EntryCount, 1 << 20));
        var pos = 0;
        for (var index = 0; index < probe.EntryCount; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (pos + 46 > cd.Length || U32(cd, pos) != CentralHeaderSignature) return null;
            var flags = U16(cd, pos + 8);
            var method = U16(cd, pos + 10);
            var dosTime = U32(cd, pos + 12);
            var crc = U32(cd, pos + 16);
            var packed32 = U32(cd, pos + 20);
            var size32 = U32(cd, pos + 24);
            var nameLen = U16(cd, pos + 28);
            var extraLen = U16(cd, pos + 30);
            var commentLen = U16(cd, pos + 32);
            var diskStart = U16(cd, pos + 34);
            var extAttr = U32(cd, pos + 38);
            var local32 = U32(cd, pos + 42);
            var next = pos + 46 + nameLen + extraLen + commentLen;
            if (next > cd.Length) return null;
            // 多卷 / 跨盘交给内核；ZIP 单盘时 diskStart 为 0 或 ZIP64 占位 0xFFFF。
            if (diskStart != 0 && diskStart != 0xFFFF) return null;

            long size = size32, packed = packed32, localOffset = local32;
            if (size32 == 0xFFFFFFFF || packed32 == 0xFFFFFFFF || local32 == 0xFFFFFFFF)
            {
                // ZIP64 extra (0x0001) 按「原始大小 / 压缩后 / 本地头偏移 / 磁盘号」顺序，
                // 只存放那些在 32 位字段里被写成 0xFFFFFFFF 的真实 64 位值。
                var ep = pos + 46 + nameLen;
                var extraEnd = ep + extraLen;
                var q = -1;
                var z64End = -1;
                while (ep + 4 <= extraEnd)
                {
                    var hid = U16(cd, ep);
                    var hsz = U16(cd, ep + 2);
                    var body = ep + 4;
                    if (body + hsz > extraEnd) break;
                    if (hid == 0x0001) { q = body; z64End = body + hsz; break; }
                    ep = body + hsz;
                }
                if (q < 0) return null;
                var cursor = q;
                if (size32 == 0xFFFFFFFF)
                {
                    if (cursor + 8 > z64End) return null;
                    size = ReadInt64(cd, cursor); cursor += 8;
                }
                if (packed32 == 0xFFFFFFFF)
                {
                    if (cursor + 8 > z64End) return null;
                    packed = ReadInt64(cd, cursor); cursor += 8;
                }
                if (local32 == 0xFFFFFFFF)
                {
                    if (cursor + 8 > z64End) return null;
                    localOffset = ReadInt64(cd, cursor);
                }
            }

            var rawName = Encoding.UTF8.GetString(cd, pos + 46, nameLen);
            var name = rawName.Replace('\\', '/').TrimStart('/');
            // ZIP 外部属性高 16 位是 Unix mode（0x4000=目录 / 0x8000=普通文件 / 0xA000=符号链接），
            // 低 16 位才是 DOS 属性；两者不能混用，否则会把所有条目误判成目录。
            var unixMode = (extAttr >> 16) & 0xF000;
            var isFolder = name.EndsWith("/", StringComparison.Ordinal) || unixMode == 0x4000;
            result.Add(new DirEntry(
                name, size, packed, localOffset, method, flags, crc, extAttr, dosTime,
                (flags & 0x1) != 0, isFolder, unixMode == 0xA000));
            pos = next;
        }
        return pos == cd.Length ? result : null;
    }

    /// <summary>快速列包；返回 null 表示交给 7-Zip 内核。</summary>
    public static CommandResult? TryList(string path, string? password,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(password)) return null;
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var probe = ArchiveProbe.Read(path);
            var dir = ReadDirectory(path, probe, ct);
            if (dir is null || dir.Count == 0) return null;
            var entries = new List<ArchiveEntry>(dir.Count);
            for (var i = 0; i < dir.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var e = dir[i];
                entries.Add(new ArchiveEntry(
                    e.Path,
                    e.Size,
                    e.PackedSize,
                    Modified(e.DosTime),
                    SevenZipRunner.FormatAttributes(e.ExternalAttributes & 0xFFFF, e.IsFolder),
                    e.Crc == 0 ? string.Empty : e.Crc.ToString("X8", CultureInfo.InvariantCulture),
                    e.Encrypted,
                    e.IsFolder,
                    MethodText(e.Method),
                    e.IsReparsePoint));
                if ((i & 0x3FF) == 0)
                    progress?.Report(new OperationProgress((int)((long)i * 100 / dir.Count), e.Path));
            }
            progress?.Report(new OperationProgress(100, dir[^1].Path));
            return new CommandResult(true, 0, string.Empty, string.Empty, null)
            {
                Entries = entries,
                PackedSize = new FileInfo(path).Length
            };
        }
        catch (OperationCanceledException)
        {
            return new CommandResult(false, 0, string.Empty, string.Empty, "已取消") { Canceled = true };
        }
        catch { return null; }
    }

    /// <summary>
    /// 选中条目快速提取（预览 / 勾选解压）；返回 null 表示交给 7-Zip 内核。
    /// 全量解压仍走内核，避免与分卷 / 特殊方法 / 冲突策略产生分歧。
    /// </summary>
    public static CommandResult? TryExtract(string path, string? password,
        IReadOnlyList<string>? requested, string outputDir,
        IProgress<OperationProgress>? progress,
        Func<string, string?>? conflictResolver, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(password)) return null;
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return null;
        if (requested is null || requested.Count == 0) return null;
        try
        {
            var probe = ArchiveProbe.Read(path);
            var dir = ReadDirectory(path, probe, ct);
            if (dir is null) return null;
            var byPath = new Dictionary<string, DirEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in dir) byPath.TryAdd(e.Path, e);

            var wanted = new List<DirEntry>();
            foreach (var raw in requested)
            {
                ct.ThrowIfCancellationRequested();
                var key = Normalize(raw);
                if (!byPath.TryGetValue(key, out var e)) return null;
                // 加密 / 非 Store+Deflate 一律交回内核（AES、BZip2、LZMA 等）。
                if (e.Encrypted || (e.Method != 0 && e.Method != 8)) return null;
                if (e.IsFolder || e.IsReparsePoint) continue;
                if (ExtractConflictPolicy.UnsafeReason(key).Length > 0) continue;
                wanted.Add(e);
            }
            if (wanted.Count == 0) return new CommandResult(true, 0, string.Empty, string.Empty, null);

            var root = Path.GetFullPath(outputDir);
            Directory.CreateDirectory(root);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                1 << 16, FileOptions.RandomAccess);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var lookup = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var ze in archive.Entries) lookup.TryAdd(Normalize(ze.FullName), ze);

            long total = 0;
            foreach (var e in wanted) total += e.Size;
            long done = 0;
            var buffer = new byte[1 << 16];
            var lastPath = wanted[^1].Path;
            foreach (var e in wanted)
            {
                ct.ThrowIfCancellationRequested();
                if (!lookup.TryGetValue(e.Path, out var ze)) return null;
                var rel = e.Path.Replace('/', Path.DirectorySeparatorChar)
                                .Replace('\\', Path.DirectorySeparatorChar);
                var target = Path.GetFullPath(Path.Combine(root, rel));
                if (!ExtractConflictPolicy.IsInsideOutput(target, root)) continue;
                if (File.Exists(target) && conflictResolver is not null)
                {
                    var decided = conflictResolver(target);
                    if (decided is null) continue;
                    target = Path.GetFullPath(decided);
                    if (!ExtractConflictPolicy.IsInsideOutput(target, root)
                        && !ExtractConflictPolicy.IsInsideTemp(target)) continue;
                }
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                using var src = ze.Open();
                using var dst = new FileStream(target, FileMode.Create, FileAccess.Write,
                    FileShare.None, 1 << 16);
                int read;
                long copied = 0;
                long lastReport = 0;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    dst.Write(buffer, 0, read);
                    copied += read;
                    // 字节口径进度：单个几十 GB 的条目在解压时，进度条必须一路走，
                    // 不能整段停在 0%（用户看到的就是「卡住了、又没进度」）。
                    // 每 4 MiB 报一次，免得几十 GB 的读把 UI 消息队列打爆。
                    if (copied - lastReport >= 4L * 1024 * 1024)
                    {
                        lastReport = copied;
                        progress?.Report(new OperationProgress(
                            (int)Math.Min(99, (done + copied) * 100 / Math.Max(1, total)), e.Path));
                    }
                }
                done += copied;
                progress?.Report(new OperationProgress(
                    (int)Math.Min(100, done * 100 / Math.Max(1, total)), e.Path));
            }
            progress?.Report(new OperationProgress(100, lastPath));
            return new CommandResult(true, 0, string.Empty, string.Empty, null);
        }
        catch (OperationCanceledException)
        {
            return new CommandResult(false, 0, string.Empty, string.Empty, "已取消") { Canceled = true };
        }
        catch { return null; }
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');

    private static string MethodText(ushort method) => method switch
    {
        0 => "Store",
        8 => "Deflate",
        9 => "Deflate64",
        12 => "BZip2",
        14 => "LZMA",
        _ => "Method " + method.ToString(CultureInfo.InvariantCulture)
    };

    private static string Modified(uint dosTime)
    {
        if (dosTime == 0) return string.Empty;
        try
        {
            var year = ((int)(dosTime >> 25) & 0x7F) + 1980;
            var month = (int)(dosTime >> 21) & 0x0F;
            var day = (int)(dosTime >> 16) & 0x1F;
            var hour = (int)(dosTime >> 11) & 0x1F;
            var minute = (int)(dosTime >> 5) & 0x3F;
            var second = ((int)dosTime & 0x1F) * 2;
            var dt = new DateTime(year, month, day, hour, minute,
                Math.Min(second, 59), DateTimeKind.Unspecified);
            return dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch { return string.Empty; }
    }

    private static ushort U16(byte[] buf, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(offset));

    private static uint U32(byte[] buf, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(offset));

    private static long ReadInt64(byte[] buf, int offset)
    {
        var v = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(offset));
        return v > long.MaxValue ? long.MaxValue : (long)v;
    }

    /// <summary>记录进度回调，用于自检进度是否单调并最终到 100。</summary>
    private sealed class ProgressRecorder : IProgress<OperationProgress>
    {
        public readonly List<int> Percents = new();
        public void Report(OperationProgress value) => Percents.Add(value.Percent);
    }

    /// <summary>自检：用真实的小 ZIP 与合成 ZIP64 尾部覆盖快速通道与降级路径。</summary>
    public static string SelfTest()
    {
        var root = Path.Combine(Path.GetTempPath(), "BaleZip-FastSelfTest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var zip = Path.Combine(root, "fast.zip");
            using (var fs = new FileStream(zip, FileMode.Create, FileAccess.Write))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                Put(za, "a.txt", "hello balezip");
                Put(za, "sub/b.txt", "second file");
                Put(za, "sub/", string.Empty);
            }
            var listed = TryList(zip, null, null, CancellationToken.None);
            var a = listed?.Entries.FirstOrDefault(e => e.Path == "a.txt");
            var okSize = a is not null && a.Size == 13 && a.PackedSize > 0 && a.Crc.Length == 8;
            var ok = listed is not null && listed.Success && listed.Entries.Count == 3 && okSize;
            var outDir = Path.Combine(root, "out");
            var extracted = TryExtract(zip, null, new[] { "a.txt" }, outDir, null, null, CancellationToken.None);
            var target = Path.Combine(outDir, "a.txt");
            var okExtract = extracted is not null && extracted.Success
                && File.Exists(target) && File.ReadAllText(target) == "hello balezip";
            var fallback = TryList(zip, "secret", null, CancellationToken.None) is null;

            // 进度必须单调递增并最终到 100：单个几十 GB 的条目解压时，
            // 进度条不能整段停在 0%（用户看到的就是「卡住了、又没进度」）。
            var recorder = new ProgressRecorder();
            TryExtract(zip, null, new[] { "a.txt" }, outDir, recorder, null, CancellationToken.None);
            var monotonic = recorder.Percents.Count > 0;
            for (var i = 1; i < recorder.Percents.Count; i++)
            {
                if (recorder.Percents[i] < recorder.Percents[i - 1]) { monotonic = false; break; }
            }
            var endsAt100 = recorder.Percents.Count > 0 && recorder.Percents[^1] == 100;
            var okProgress = monotonic && endsAt100;

            // 合成 ZIP64 尾部：只验证目录解析的降级行为（不是合法 ZIP，ZipArchive 不会接管）。
            var z64 = Path.Combine(root, "zip64-tail.zip");
            File.WriteAllBytes(z64, BuildZip64Tail());
            var degraded = TryList(z64, null, null, CancellationToken.None) is null;

            return string.Join(Environment.NewLine,
                $"zip-fast list: ok={ok} entries={listed?.Entries.Count ?? 0} size={a?.Size ?? 0} crc={(a?.Crc.Length ?? 0) == 8}",
                $"zip-fast extract: ok={okExtract} bytes={(File.Exists(target) ? new FileInfo(target).Length : 0)}",
                $"zip-fast progress: ok={okProgress} reports={recorder.Percents.Count} last={(recorder.Percents.Count > 0 ? recorder.Percents[^1] : -1)}",
                $"zip-fast fallback: password={fallback} zip64-tail={degraded}");
        }
        catch (Exception ex)
        {
            return "zip-fast EXCEPTION: " + ex.Message;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }

    private static void Put(ZipArchive archive, string name, string text)
    {
        var entry = archive.CreateEntry(name);
        if (text.Length == 0) return;
        using var s = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    /// <summary>仿 ArchiveProbe 自检夹具的 ZIP64 尾部（只有尾部结构，无本地文件头）。</summary>
    private static byte[] BuildZip64Tail()
    {
        var buf = new byte[4096];
        const int eocd = 4096 - 22;
        const int loc = eocd - 20;
        const int z64 = loc - 56;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(z64), 0x06064B50);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 4), 44);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 24), 55732);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 32), 55732);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 40), 3898);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(z64 + 48), 100);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(loc), 0x07064B50);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(loc + 8), (ulong)z64);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(eocd), 0x06054B50);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(eocd + 12), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(eocd + 16), 0xFFFFFFFF);
        return buf;
    }
}
