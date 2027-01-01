using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SevenZip;

namespace BaleZip;

public sealed record ArchiveEntry(
    string Path,
    long Size,
    long PackedSize,
    string Modified,
    string Attributes,
    string Crc,
    bool Encrypted,
    bool IsFolder,
    string Method = "",
    bool IsReparsePoint = false)
{
    public string SizeText => SevenZipRunner.FormatSize(Size);
    public string PackedText => SevenZipRunner.FormatSize(PackedSize);
}

/// <summary>压缩 / 解压过程中的进度快照：百分比（0-100）+ 当前处理的条目名。</summary>
public sealed record OperationProgress(int Percent, string CurrentFile);

public sealed record CommandResult(
    bool Success,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    string? FriendlyError)
{
    public List<ArchiveEntry> Entries { get; init; } = new();
    public long PackedSize { get; init; }
    /// <summary>用户主动取消：内核已中止，不算失败，也不再报告 100%。</summary>
    public bool Canceled { get; init; }
    public bool IsWrongPassword =>
        FriendlyError is "密码错误" or "需要密码" ||
        StandardOutput.Contains("Wrong password", StringComparison.OrdinalIgnoreCase) ||
        StandardError.Contains("Wrong password", StringComparison.OrdinalIgnoreCase);
    public bool IsCrcError => FriendlyError == "压缩包损坏（CRC 校验失败）";
}

public sealed record CreateOptions(
    string ArchivePath,
    IReadOnlyList<string> Inputs,
    string Format,
    int Level,
    string? Password,
    string? VolumeSize,
    IReadOnlyList<string>? ExcludePatterns = null,
    bool SingleFolderNoRoot = false);

/// <summary>
/// In-process 7-Zip SDK layer. Uses the COM interface exposed by 7z.dll
/// (via Squid-Box.SevenZipSharp.Lite, LGPL-3.0). No 7z.exe subprocess,
/// no command line parsing, no console window.
/// </summary>
public static class SevenZipRunner
{
    private static readonly object Gate = new();
    private static bool _libraryReady;
    private static string? _libraryPath;

    /// <summary>实际加载的随包 tools\7z.dll 文件版本；读取失败返回 unknown。</summary>
    public static string KernelDllVersion()
    {
        EnsureLibrary();
        try
        {
            var version = FileVersionInfo.GetVersionInfo(_libraryPath!).FileVersion;
            return string.IsNullOrWhiteSpace(version) ? "unknown" : version.Trim();
        }
        catch { return "unknown"; }
    }

    /// <summary>界面展示用内核文案，版本号取自实际加载的 7z.dll，不写死版本。</summary>
    public static string KernelVersion()
    {
        var version = KernelDllVersion();
        return version == "unknown"
            ? "7-Zip SDK · 进程内"
            : $"7-Zip SDK {version} · 进程内";
    }

    private static void EnsureLibrary()
    {
        lock (Gate)
        {
            if (_libraryReady) return;
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "tools", "7z.dll"),
                // Dev build: bin\Debug\<tfm> -> src\tools\7z.dll
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tools", "7z.dll")
            };
            var dll = candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("找不到 7-Zip SDK 内核 tools\\7z.dll");
            SevenZipBase.SetLibraryPath(dll);
            _libraryPath = dll;
            _libraryReady = true;
        }
    }

    /// <summary>
    /// 进度汇总器：字节口径（已读字节 / 总字节）与条目口径（已完成条目数）各留一份，
    /// 合并成单调不回退的百分比。7-Zip SDK 的字节百分比偶尔先跳到 100 再回落，
    /// 这里用「只增不减」抹平，避免界面上的进度条倒退。
    /// </summary>
    private sealed class ProgressTracker
    {
        private readonly IProgress<OperationProgress>? _sink;
        private int _bytePercent = -1;
        private int _filePercent;
        private int _lastPercent;
        private string _currentFile = string.Empty;

        public ProgressTracker(IProgress<OperationProgress>? sink) => _sink = sink;

        /// <summary>字节口径更新（压缩 / 解压过程中按字节推进）。</summary>
        public void ReportBytes(int percent)
        {
            if (percent > _bytePercent) _bytePercent = percent;
            Emit(null);
        }

        /// <summary>条目口径更新：顺带刷新「当前处理的文件」名。</summary>
        public void ReportFile(int percent, string? file)
        {
            if (percent > _filePercent) _filePercent = percent;
            Emit(file);
        }

        /// <summary>强制置为完成（仅在未取消时调用）。</summary>
        public void ReportDone(string? file = null)
        {
            if (!string.IsNullOrEmpty(file)) _currentFile = file;
            _lastPercent = 100;
            _sink?.Report(new OperationProgress(100, _currentFile));
        }

        private void Emit(string? file)
        {
            if (!string.IsNullOrEmpty(file)) _currentFile = file;
            var p = _bytePercent >= 0 ? _bytePercent : _filePercent;
            if (p > _lastPercent) _lastPercent = p;
            _sink?.Report(new OperationProgress(Math.Clamp(_lastPercent, 0, 100), _currentFile));
        }
    }

    public static Task<CommandResult> ListAsync(string archivePath, string? password,
        CancellationToken ct = default, IProgress<OperationProgress>? progress = null)
        => Task.Run(() =>
        {
            // ZIP / ZIP64 快速通道：只读中央目录即可列包，避免 7-Zip 逐条目 COM 属性调用
            // 在数万条目上放大成几十万次跨进程调用。失败一律降级到内核。
            var fast = ZipFastReader.TryList(archivePath, password, progress, ct);
            if (fast is not null) return fast;
            EnsureLibrary();
            try
            {
                using var ex = new SevenZipExtractor(archivePath, password ?? string.Empty);
                var packedSizes = TryReadZipPackedSizes(archivePath);
                // 逐条目检查取消：超大包（数万条目）列包期间不再只能干等。
                var entries = new List<ArchiveEntry>();
                foreach (var fi in ex.ArchiveFileData)
                {
                    ct.ThrowIfCancellationRequested();
                    entries.Add(ToEntry(fi, packedSizes));
                }
                return new CommandResult(true, 0, string.Empty, string.Empty, null)
                {
                    Entries = entries,
                    PackedSize = ex.PackedSize
                };
            }
            catch (OperationCanceledException)
            {
                return new CommandResult(false, 0, string.Empty, string.Empty, "已取消") { Canceled = true };
            }
            catch (Exception ex) { return Fail(ex); }
        });

    public static Task<CommandResult> TestAsync(string archivePath, string? password, CancellationToken ct = default)
        => Task.Run(() =>
        {
            EnsureLibrary();
            try
            {
                using var ex = new SevenZipExtractor(archivePath, password ?? string.Empty);
                var ok = ex.Check();
                return ok
                    ? new CommandResult(true, 0, string.Empty, string.Empty, null)
                    : new CommandResult(false, 1, string.Empty, string.Empty, "压缩包损坏（CRC 校验失败）");
            }
            catch (Exception ex) { return Fail(ex); }
        }, ct);

    /// <summary>
    /// 解压；conflictResolver 在目标文件已存在时决定落盘路径（返回原路径=覆盖，返回新路径=重命名，
    /// 返回 null=跳过）。无论是否提供决策回调，都强制校验落盘路径：越出目标目录或落在系统目录的
    /// 路径一律改写到临时丢弃文件，绝不静默写到目标目录之外。
    /// progress 报告百分比与当前条目名；ct 被取消时中止解压并返回 Canceled 结果。
    /// </summary>
    public static Task<CommandResult> ExtractAsync(
        string archivePath,
        string outputDir,
        string? password,
        IReadOnlyList<string>? entries,
        IProgress<OperationProgress>? progress,
        Func<string, string?>? conflictResolver = null,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            // 选中条目（含内容预览）走 ZIP 快速通道：内核任何提取路径都会先全量取
            // ArchiveFileData，超大包上等于重复一次「几分钟列包」。失败降级到内核。
            var fast = ZipFastReader.TryExtract(archivePath, password, entries, outputDir,
                progress, conflictResolver, ct);
            if (fast is not null) return fast;
            EnsureLibrary();
            var root = Path.GetFullPath(outputDir);
            Directory.CreateDirectory(root);
            var guardDiscard = Path.Combine(Path.GetTempPath(),
                "BaleZip-GuardDiscard-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                if (ct.IsCancellationRequested)
                    return new CommandResult(false, 0, string.Empty, string.Empty, "已取消") { Canceled = true };
                var tracker = new ProgressTracker(progress);
                var canceled = false;
                using var ex = new SevenZipExtractor(archivePath, password ?? string.Empty);
                ex.Extracting += (_, e) => tracker.ReportBytes(e.PercentDone);
                // 每开始写一个条目就检查一次取消：内核在条目边界处中止，已写出的文件保留。
                ex.FileExtractionStarted += (_, e) =>
                {
                    if (ct.IsCancellationRequested) { e.Cancel = true; canceled = true; }
                    tracker.ReportFile(e.PercentDone, e.FileInfo.FileName);
                };
                ex.FileExists += (_, e) =>
                {
                    try
                    {
                        var raw = e.FileName;
                        if (!ExtractConflictPolicy.IsInsideOutput(raw, root))
                        {
                            e.FileName = guardDiscard;
                            return;
                        }
                        var decided = conflictResolver is null ? raw : conflictResolver(raw);
                        if (decided is null) { e.FileName = guardDiscard; return; }
                        e.FileName = ExtractConflictPolicy.IsInsideOutput(decided, root)
                            || ExtractConflictPolicy.IsInsideTemp(decided)
                            ? decided
                            : guardDiscard;
                    }
                    catch { e.FileName = guardDiscard; } // 决策异常时改写到丢弃文件，绝不静默覆盖
                };
                var all = ex.ArchiveFileData.ToArray();
                var attrByPath = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                foreach (var fi in all) attrByPath[fi.FileName] = fi.Attributes;
                bool Unsafe(string path)
                {
                    if (ExtractConflictPolicy.UnsafeReason(path).Length > 0) return true;
                    if (attrByPath.TryGetValue(path, out var attr) && (attr & 0x400u) != 0) return true;
                    // 相对路径形式（如子目录条目）用文件名兜底匹配属性
                    var key = path.Replace('/', '\\');
                    return attrByPath.TryGetValue(key, out attr) && (attr & 0x400u) != 0;
                }
                var requested = entries is { Count: > 0 } ? entries.ToList() : null;
                var hasUnsafe = requested is not null
                    ? requested.Any(Unsafe)
                    : all.Any(f => Unsafe(f.FileName));
                if (hasUnsafe)
                {
                    // 恶意条目或链接条目绝不交给内核，只解压过滤后的安全条目。
                    var safe = requested is not null
                        ? requested.Where(p => !Unsafe(p)).ToArray()
                        : all.Where(f => !Unsafe(f.FileName)).Select(f => f.FileName).ToArray();
                    if (safe.Length > 0) ex.ExtractFiles(root, safe);
                }
                else if (requested is not null)
                    ex.ExtractFiles(root, requested.ToArray());
                else
                    ex.ExtractArchive(root);
                if (canceled)
                    return new CommandResult(false, 0, string.Empty, string.Empty, "已取消") { Canceled = true };
                tracker.ReportDone();
                return new CommandResult(true, 0, string.Empty, string.Empty, null);
            }
            catch (Exception ex) { return FailExtract(ex, archivePath, password); }
            finally
            {
                try { if (File.Exists(guardDiscard)) File.Delete(guardDiscard); } catch { /* ignore */ }
            }
            // 取消令牌只在委托内部检查：预先取消也要走完流程并返回 Canceled，
            // 而不是让 Task.Run 直接抛 OperationCanceledException。
        });

    public static Task<CommandResult> CreateAsync(
        CreateOptions options,
        IProgress<OperationProgress>? progress,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            EnsureLibrary();
            try
            {
                if (ct.IsCancellationRequested)
                    return new CommandResult(false, 0, string.Empty, string.Empty, "已取消") { Canceled = true };
                var dir = Path.GetDirectoryName(options.ArchivePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var volume = ParseVolumeSize(options.VolumeSize);
                var isZip = options.Format.Equals("zip", StringComparison.OrdinalIgnoreCase);
                // SevenZipSharp appends .001/.002... itself; the UI pre-appends .001 for volumes.
                var baseName = volume > 0 && options.ArchivePath.EndsWith(".001", StringComparison.OrdinalIgnoreCase)
                    ? options.ArchivePath[..^4]
                    : options.ArchivePath;

                var compressor = new SevenZipCompressor
                {
                    ArchiveFormat = isZip ? OutArchiveFormat.Zip : OutArchiveFormat.SevenZip,
                    CompressionLevel = MapLevel(options.Level),
                    ZipEncryptionMethod = ZipEncryptionMethod.Aes256,
                    DirectoryStructure = true,
                    PreserveDirectoryRoot = false,
                    // 7-Zip SDK only exposes volume creation for its own 7z format.
                    // For zip we split the finished archive afterwards instead.
                    VolumeSize = !isZip && volume > 0 ? volume : 0
                };
                var tracker = new ProgressTracker(progress);
                var canceled = false;
                compressor.Compressing += (_, e) => tracker.ReportBytes(e.PercentDone);
                // 每开始压一个条目就检查一次取消：内核在条目边界处中止。
                compressor.FileCompressionStarted += (_, e) =>
                {
                    if (ct.IsCancellationRequested) { e.Cancel = true; canceled = true; }
                    tracker.ReportFile(e.PercentDone, e.FileName);
                };

                // CompressFiles 只吃文件路径，传文件夹会漏内容 / 报错。
                // 用 FileDictionary 展开目录并保留包内相对路径，文件与文件夹可混选。
                var dict = BuildFileDictionary(options.Inputs, options.ExcludePatterns, options.SingleFolderNoRoot);
                if (dict.Count == 0)
                    return new CommandResult(false, 1, string.Empty, string.Empty,
                        "没有可压缩的文件（所选项目为空、全是空文件夹，或全被排除规则过滤）");
                compressor.CompressFileDictionary(dict, baseName, options.Password ?? string.Empty);

                var produced = volume > 0 ? baseName : options.ArchivePath;
                if (canceled)
                {
                    // 取消后留下的是半成品，绝不能让用户拿到一个坏掉的压缩包。
                    DeletePartialArchive(produced);
                    return new CommandResult(false, 0, string.Empty, string.Empty, "已取消") { Canceled = true };
                }
                if (volume > 0 && isZip && File.Exists(produced))
                    SplitIntoVolumes(produced, volume);

                tracker.ReportDone();
                return new CommandResult(true, 0, string.Empty, string.Empty, null);
            }
            catch (Exception ex) { return Fail(ex); }
            // 同上：取消在委托内部处理，预先取消返回 Canceled 而非抛异常。
        });

    /// <summary>删除取消压缩留下的半成品：本体 + .001/.002… 分卷。只按固定后缀匹配，不碰别的文件。</summary>
    private static void DeletePartialArchive(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
        try
        {
            var dir = Path.GetDirectoryName(path) ?? string.Empty;
            var stem = Path.GetFileName(path);
            if (dir.Length == 0 || !Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, stem + ".*"))
            {
                var suffix = Path.GetFileName(file)[stem.Length..];
                if (suffix.Length == 4 && suffix[0] == '.'
                    && suffix[1..].All(char.IsDigit))
                {
                    try { File.Delete(file); } catch { /* ignore */ }
                }
            }
        }
        catch { /* ignore */ }
    }

    /// <summary>包内条目名 -> 磁盘文件绝对路径；目录递归展开，重名自动加 (2)。</summary>
    private static Dictionary<string, string> BuildFileDictionary(
        IReadOnlyList<string> inputs,
        IReadOnlyList<string>? excludePatterns,
        bool singleFolderNoRoot)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var matchers = CompileExcludePatterns(excludePatterns);
        foreach (var raw in inputs)
        {
            var path = Path.GetFullPath(raw);
            if (Directory.Exists(path))
            {
                var root = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var rootName = Path.GetFileName(root);
                // 「只压缩单个文件夹时不创建根文件夹」仅在唯一输入且为文件夹时生效。
                var stripRoot = singleFolderNoRoot && inputs.Count == 1;
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (IsExcluded(file, rel, matchers)) continue;
                    AddEntry(dict, stripRoot ? rel : rootName + "/" + rel, file);
                }
            }
            else if (File.Exists(path))
            {
                if (IsExcluded(path, Path.GetFileName(path), matchers)) continue;
                AddEntry(dict, Path.GetFileName(path), path);
            }
        }
        return dict;
    }

    private static List<Regex> CompileExcludePatterns(IReadOnlyList<string>? patterns)
    {
        var list = new List<Regex>();
        if (patterns is null) return list;
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var expr = "^" + Regex.Escape(raw.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            list.Add(new Regex(expr, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        }
        return list;
    }

    private static bool IsExcluded(string filePath, string entryPath, List<Regex> matchers)
    {
        if (matchers.Count == 0) return false;
        var fileName = Path.GetFileName(filePath);
        var normalized = entryPath.Replace('\\', '/');
        foreach (var re in matchers)
            if (re.IsMatch(fileName) || re.IsMatch(normalized)) return true;
        return false;
    }

    private static void AddEntry(Dictionary<string, string> dict, string entry, string file)
    {
        var name = entry;
        var ext = Path.GetExtension(entry);
        var stem = entry[..^ext.Length];
        for (var n = 2; dict.ContainsKey(name); n++)
            name = $"{stem} ({n}){ext}";
        dict[name] = file;
    }

    private static ArchiveEntry ToEntry(ArchiveFileInfo fi, Dictionary<string, long> packedSizes)
    {
        var path = fi.FileName.Replace('\\', '/').TrimStart('/');
        packedSizes.TryGetValue(path, out var packed);
        return new ArchiveEntry(
            fi.FileName,
            fi.Size > long.MaxValue ? long.MaxValue : (long)fi.Size,
            packed,
            fi.LastWriteTime == default ? string.Empty : fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            FormatAttributes(fi.Attributes, fi.IsDirectory),
            fi.Crc == 0 ? string.Empty : fi.Crc.ToString("X8", CultureInfo.InvariantCulture),
            fi.Encrypted,
            fi.IsDirectory,
            string.IsNullOrWhiteSpace(fi.Method) ? string.Empty : fi.Method.Trim(),
            (fi.Attributes & 0x400u) != 0);
    }

    internal static string FormatAttributes(uint attr, bool isDirectory)
    {
        var sb = new StringBuilder();
        if (isDirectory || (attr & 0x10) != 0) sb.Append('D');
        if ((attr & 0x01) != 0) sb.Append('R');
        if ((attr & 0x02) != 0) sb.Append('H');
        if ((attr & 0x04) != 0) sb.Append('S');
        if ((attr & 0x20) != 0) sb.Append('A');
        if ((attr & 0x400u) != 0) sb.Append('L');
        var rest = attr & ~0x437u;
        if (rest != 0) sb.Append('+');
        return sb.ToString();
    }

    /// <summary>
    /// SevenZipSharp 的 ArchiveFileInfo 不暴露每条目压缩后大小；对 ZIP 只读解析中央目录补齐。
    /// 用 ArchiveProbe 定位目录（含 ZIP64 EOCD 的真实偏移），并限制一次性读入上限，
    /// 避免超大包把整个中央目录塞进内存；失败则列显示为「—」，不修改源文件。
    /// </summary>
    private static Dictionary<string, long> TryReadZipPackedSizes(string archivePath)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return map;
            var probe = ArchiveProbe.Read(archivePath);
            if (!probe.CentralDirectoryUsable) return map;
            using var fs = File.OpenRead(archivePath);
            fs.Seek(probe.CentralDirectoryOffset, SeekOrigin.Begin);
            var cd = new byte[(int)probe.CentralDirectorySize];
            fs.ReadExactly(cd);
            var pos = 0;
            for (long n = 0; n < probe.EntryCount && pos + 46 <= cd.Length; n++)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos)) != 0x02014B50) break;
                var packed = (long)BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 20));
                var uncomp = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 24));
                var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 28));
                var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 30));
                var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 32));
                var localOff = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos + 42));
                var next = pos + 46 + nameLen + extraLen + commentLen;
                if (next > cd.Length) break;
                // ZIP64 extra (0x0001) 按「原始大小 / 压缩后 / 本地头偏移」顺序存放
                // 那些在 32 位字段里被写成 0xFFFFFFFF 的真实 64 位值。
                if (packed == 0xFFFFFFFF || uncomp == 0xFFFFFFFF || localOff == 0xFFFFFFFF)
                {
                    var ep = pos + 46 + nameLen;
                    var extraEnd = ep + extraLen;
                    while (ep + 4 <= extraEnd)
                    {
                        var hid = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(ep));
                        var hsz = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(ep + 2));
                        var body = ep + 4;
                        if (body + hsz > extraEnd) break;
                        if (hid == 0x0001)
                        {
                            var q = body;
                            if (uncomp == 0xFFFFFFFF && q + 8 <= body + hsz) q += 8;
                            if (packed == 0xFFFFFFFF && q + 8 <= body + hsz)
                            {
                                var raw = BinaryPrimitives.ReadUInt64LittleEndian(cd.AsSpan(q));
                                packed = raw > long.MaxValue ? long.MaxValue : (long)raw;
                            }
                        }
                        ep = body + hsz;
                    }
                }
                var name = Encoding.UTF8.GetString(cd, pos + 46, nameLen).Replace('\\', '/').TrimStart('/');
                if (packed > 0 && name.Length > 0) map[name] = packed;
                pos = next;
            }
        }
        catch
        {
            // 非标准 ZIP / 加密中央目录 / 读取失败：该列保持「—」，不影响列包与解压。
        }
        return map;
    }

    private static CompressionLevel MapLevel(int level) => level switch
    {
        <= 1 => CompressionLevel.Fast,
        <= 3 => CompressionLevel.Low,
        <= 5 => CompressionLevel.Normal,
        <= 7 => CompressionLevel.High,
        _ => CompressionLevel.Ultra
    };

    private static long ParseVolumeSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var s = text.Trim().ToLowerInvariant();
        if (s is "不分卷" or "none" or "0") return 0;
        var unit = s[^1];
        var number = unit is 'b' or 'k' or 'm' or 'g' ? s[..^1] : s;
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0)
            return 0;
        var mult = unit switch { 'k' => 1024d, 'm' => 1024d * 1024, 'g' => 1024d * 1024 * 1024, _ => 1d };
        var bytes = value * mult;
        return bytes > long.MaxValue ? long.MaxValue : (long)bytes;
    }

    private static void SplitIntoVolumes(string file, long size)
    {
        var buffer = new byte[81920];
        using var input = File.OpenRead(file);
        var index = 1;
        while (input.Position < input.Length)
        {
            var part = file + "." + index.ToString("D3", CultureInfo.InvariantCulture);
            using (var output = File.Create(part))
            {
                long remaining = size;
                while (remaining > 0)
                {
                    var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read == 0) break;
                    output.Write(buffer, 0, read);
                    remaining -= read;
                }
            }
            index++;
        }
        input.Dispose();
        File.Delete(file);
    }

    private static CommandResult Fail(Exception ex)
    {
        var text = ex.ToString();
        var friendly = DescribeError(text);
        var code = friendly is "需要密码" or "密码错误" ? 2 : 1;
        return new CommandResult(false, code, string.Empty, text, friendly);
    }

    /// <summary>
    /// 7-Zip SDK reports a wrong password as a generic "Data error" when archive
    /// headers are not encrypted. Probe the encrypted flag to give a friendly hint.
    /// </summary>
    private static CommandResult FailExtract(Exception ex, string archivePath, string? password)
    {
        var result = Fail(ex);
        if (result.FriendlyError != "压缩包损坏（CRC 校验失败）") return result;
        try
        {
            using var probe = new SevenZipExtractor(archivePath, password ?? string.Empty);
            if (probe.ArchiveFileData.Any(f => f.Encrypted))
            {
                var friendly = string.IsNullOrEmpty(password) ? "需要密码" : "密码错误";
                return result with { FriendlyError = friendly, ExitCode = 2 };
            }
        }
        catch { /* fall through to the original CRC diagnosis */ }
        return result;
    }

    private static string DescribeError(string text)
    {
        if (text.Contains("Wrong password", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("密码错误", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Invalid password", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("0x80070057", StringComparison.OrdinalIgnoreCase))
            return "密码错误";
        if (text.Contains("CRC", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Data Error", StringComparison.OrdinalIgnoreCase))
            return "压缩包损坏（CRC 校验失败）";
        if (text.Contains("encrypted", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("password", StringComparison.OrdinalIgnoreCase))
            return "需要密码";
        if (text.Contains("cannot open", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Could not find file", StringComparison.OrdinalIgnoreCase))
            return "找不到指定文件";
        return "7-Zip SDK 调用失败";
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double d = bytes;
        int i = 0;
        while (d >= 1024 && i < units.Length - 1) { d /= 1024; i++; }
        return $"{d:0.##} {units[i]}";
    }

    // 无 UI 端到端自检：中文路径 + AES-256 密码 + 分卷 + 解压 + 列表 + CRC
    public static async Task<string> SelfTestAsync()
    {
        var log = new StringBuilder();
        log.AppendLine($"kernel-dll-version: {KernelDllVersion()}");
        var root = Path.Combine(Path.GetTempPath(), "BaleZipSelfTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var cnDir = Path.Combine(root, "中文测试目录");
            Directory.CreateDirectory(cnDir);
            var srcFile = Path.Combine(cnDir, "你好 世界.txt");
            const string payload = "BaleZip 压缩内核自检\nBaleZip + 7-Zip SDK AES-256 分卷测试";
            await File.WriteAllTextAsync(srcFile, payload, Encoding.UTF8);
            var archive = Path.Combine(root, "测试 压缩包.7z");

            var created = await CreateAsync(new CreateOptions(
                archive, new[] { srcFile }, "7z", 5, "P@ssw0rd!", "1k"), null, CancellationToken.None);
            log.AppendLine($"create: ok={created.Success} exit={created.ExitCode} err={created.FriendlyError}");
            if (!created.Success) log.AppendLine(created.StandardError[..Math.Min(600, created.StandardError.Length)]);

            var volumes = Directory.GetFiles(root, "测试 压缩包.7z.*").OrderBy(p => p).ToArray();
            log.AppendLine($"volumes: {volumes.Length}");
            var firstVolume = volumes.Length > 0 ? volumes[0] : archive;

            var wrong = await ExtractAsync(firstVolume, Path.Combine(root, "wrong"), "错误密码", null, null);
            log.AppendLine($"wrong password: ok={wrong.Success} friendly={wrong.FriendlyError}");
            if (wrong.FriendlyError != "密码错误") log.AppendLine("wrong-detail: " + wrong.StandardError[..Math.Min(4000, wrong.StandardError.Length)]);

            var outDir = Path.Combine(root, "解压输出");
            var extracted = await ExtractAsync(firstVolume, outDir, "P@ssw0rd!", null, null);
            log.AppendLine($"extract: ok={extracted.Success} exit={extracted.ExitCode} err={extracted.FriendlyError}");
            if (!extracted.Success) log.AppendLine(extracted.StandardError[..Math.Min(600, extracted.StandardError.Length)]);
            var restored = Path.Combine(outDir, "你好 世界.txt");
            log.AppendLine($"restored: {File.Exists(restored)}");
            if (File.Exists(restored))
                log.AppendLine($"content-match: {(await File.ReadAllTextAsync(restored, Encoding.UTF8)) == payload}");

            var listed = await ListAsync(firstVolume, "P@ssw0rd!");
            log.AppendLine($"list: count={listed.Entries.Count} first={(listed.Entries.Count > 0 ? listed.Entries[0].Path : "none")}");

            var tested = await TestAsync(firstVolume, "P@ssw0rd!");
            log.AppendLine($"test: ok={tested.Success}");

            // 内容预览走的正是「按条目名单解压」这条路径
            var previewDir = Path.Combine(root, "预览单条");
            var single = listed.Entries.Count > 0
                ? await ExtractAsync(firstVolume, previewDir, "P@ssw0rd!", new[] { listed.Entries[0].Path }, null)
                : new CommandResult(false, 1, string.Empty, string.Empty, "no entries");
            var previewFiles = Directory.Exists(previewDir)
                ? Directory.EnumerateFiles(previewDir, "*", SearchOption.AllDirectories).Count() : 0;
            log.AppendLine($"single-extract: ok={single.Success} files={previewFiles} err={single.FriendlyError}");

            var noPass = await ExtractAsync(firstVolume, Path.Combine(root, "nopass"), null, null, null);
            log.AppendLine($"no-password: ok={noPass.Success} friendly={noPass.FriendlyError}");

            var zip = Path.Combine(root, "示例.zip");
            var zipCreated = await CreateAsync(new CreateOptions(
                zip, new[] { srcFile }, "zip", 5, "ZipPwd", null), null, CancellationToken.None);
            log.AppendLine($"zip: ok={zipCreated.Success} err={zipCreated.FriendlyError}");

            // 文件夹输入（拖拽 / 多选常见路径）：展开目录、保留包内相对路径、无密码也能读
            var folder = Path.Combine(root, "待打包 文件夹");
            Directory.CreateDirectory(Path.Combine(folder, "子目录"));
            await File.WriteAllTextAsync(Path.Combine(folder, "根文件.txt"), "root-file", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(folder, "子目录", "里面.txt"), "nested-file", Encoding.UTF8);
            var folderZip = Path.Combine(root, "文件夹打包.zip");
            var fc = await CreateAsync(new CreateOptions(
                folderZip, new[] { folder }, "zip", 5, null, null), null, CancellationToken.None);
            log.AppendLine($"directory-pack: ok={fc.Success} err={fc.FriendlyError}");
            var fl = await ListAsync(folderZip, null);
            log.AppendLine($"directory-list: ok={fl.Success} count={fl.Entries.Count} paths={string.Join("|", fl.Entries.Select(e => e.Path))}");
            var fout = Path.Combine(root, "文件夹解压");
            var fe = await ExtractAsync(folderZip, fout, null, null, null);
            var nested = Path.Combine(fout, "待打包 文件夹", "子目录", "里面.txt");
            log.AppendLine($"directory-roundtrip: ok={fe.Success} nested={(File.Exists(nested) ? await File.ReadAllTextAsync(nested, Encoding.UTF8) : "missing")}");

            var zipVol = Path.Combine(root, "分卷测试.zip.001");
            var zv = await CreateAsync(new CreateOptions(
                zipVol, new[] { srcFile }, "zip", 5, null, "1k"), null, CancellationToken.None);
            var zvFiles = Directory.GetFiles(root, "分卷测试.zip.*").OrderBy(p => p).ToArray();
            log.AppendLine($"zip-volume: ok={zv.Success} parts={zvFiles.Length} err={zv.FriendlyError}");
            if (zvFiles.Length > 0)
            {
                var zvOpen = await ListAsync(zvFiles[0], null);
                log.AppendLine($"zip-volume-list: ok={zvOpen.Success} count={zvOpen.Entries.Count}");
            }

            // 压缩排除规则、单文件夹不建根、压缩后 CRC 校验：内核层闭环自检。
            var packDir = Path.Combine(root, "待打包 排除测试");
            Directory.CreateDirectory(packDir);
            await File.WriteAllTextAsync(Path.Combine(packDir, "keep.txt"), "keep", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(packDir, "Thumbs.db"), "thumb", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(packDir, "skip.bak"), "bak", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(packDir, "skip.tmp"), "tmp", Encoding.UTF8);
            var excluded = AppSettings.ParseExcludePatterns("*.bak; *.tmp;", true);
            var filteredZip = Path.Combine(root, "排除测试.zip");
            var filteredCreate = await CreateAsync(new CreateOptions(
                filteredZip, new[] { packDir }, "zip", 5, null, null, excluded, false), null, CancellationToken.None);
            var filteredList = await ListAsync(filteredZip, null);
            var filteredNames = filteredList.Entries.Select(e => e.Path.Replace('\\', '/')).ToArray();
            log.AppendLine($"exclude-rules: ok={filteredCreate.Success && filteredList.Success} only-keep={filteredNames.Length == 1 && filteredNames[0].EndsWith("/keep.txt", StringComparison.OrdinalIgnoreCase)}");
            var verifyFiltered = await TestAsync(filteredZip, null);
            log.AppendLine($"verify-after-compress: ok={verifyFiltered.Success}");

            var flatZip = Path.Combine(root, "单文件夹不建根.zip");
            var flatCreate = await CreateAsync(new CreateOptions(
                flatZip, new[] { packDir }, "zip", 5, null, null, excluded, true), null, CancellationToken.None);
            var flatList = await ListAsync(flatZip, null);
            var flatNames = flatList.Entries.Select(e => e.Path.Replace('\\', '/')).ToArray();
            log.AppendLine($"single-folder-no-root: ok={flatCreate.Success && flatList.Success} flat={flatNames.Length == 1 && flatNames[0].Equals("keep.txt", StringComparison.OrdinalIgnoreCase)}");

            // 覆盖策略端到端自检：验证 7-Zip SDK FileExists 事件的覆盖 / 跳过 / 重命名回调行为。
            var conflictDir = Path.Combine(root, "冲突解压");
            Directory.CreateDirectory(conflictDir);
            var conflictTarget = Path.Combine(conflictDir, "keep.txt");
            await File.WriteAllTextAsync(conflictTarget, "OLD", Encoding.UTF8);
            var conflictZip = Path.Combine(root, "冲突包.zip");
            await CreateAsync(new CreateOptions(conflictZip, new[] { Path.Combine(packDir, "keep.txt") },
                "zip", 5, null, null), null, CancellationToken.None);

            var ow = await ExtractAsync(conflictZip, conflictDir, null, null, null, raw => raw);
            log.AppendLine($"overwrite-policy: ok={ow.Success} replaced={(await File.ReadAllTextAsync(conflictTarget, Encoding.UTF8)) == "keep"}");

            // SevenZipSharp 的 FileExists 对 FileName=null 仍会写原路径，
            // 因此跳过必须「不把这些条目传给解压」；未预判到的冲突则改写到丢弃文件。
            await File.WriteAllTextAsync(conflictTarget, "OLD", Encoding.UTF8);
            var discard = Path.Combine(root, "discard.tmp");
            var sk = await ExtractAsync(conflictZip, conflictDir, null, null, null, _ => discard);
            log.AppendLine($"skip-policy: ok={sk.Success} preserved={(await File.ReadAllTextAsync(conflictTarget, Encoding.UTF8)) == "OLD"} discarded={File.Exists(discard)}");

            await File.WriteAllTextAsync(conflictTarget, "OLD", Encoding.UTF8);
            var renamed = Path.Combine(conflictDir, "keep (2).txt");
            var rn = await ExtractAsync(conflictZip, conflictDir, null, null, null, _ => renamed);
            log.AppendLine($"rename-policy: ok={rn.Success} original={(await File.ReadAllTextAsync(conflictTarget, Encoding.UTF8)) == "OLD"} new={(File.Exists(renamed) ? await File.ReadAllTextAsync(renamed, Encoding.UTF8) : "missing") == "keep"}");

            // P0-1 落盘安全：手写含越界 / 设备名 / ADS / 结尾点条目的 ZIP，断言危险条目零落盘。
            var maliciousZip = Path.Combine(root, "恶意条目.zip");
            using (var fs = File.Create(maliciousZip))
            using (var za = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (var name in new[] { "../escape.txt", "CON.txt", "a.txt:stream.txt", "trail." })
                {
                    using var writer = new StreamWriter(za.CreateEntry(name).Open(), Encoding.UTF8);
                    writer.Write("evil");
                }
                using var safeWriter = new StreamWriter(za.CreateEntry("safe.txt").Open(), Encoding.UTF8);
                safeWriter.Write("safe-content");
            }
            var safeOut = Path.Combine(root, "安全解压");
            var malicious = await ExtractAsync(maliciousZip, safeOut, null, null, null);
            var blockedOutside = !File.Exists(Path.Combine(root, "escape.txt"))
                && !File.Exists(Path.Combine(safeOut, "CON.txt"))
                && !File.Exists(Path.Combine(safeOut, "a.txt:stream.txt"))
                && !File.Exists(Path.Combine(safeOut, "trail."));
            var safeKept = File.Exists(Path.Combine(safeOut, "safe.txt"))
                && await File.ReadAllTextAsync(Path.Combine(safeOut, "safe.txt"), Encoding.UTF8) == "safe-content";
            log.AppendLine($"unsafe-entries: ok={malicious.Success} blocked={blockedOutside} safe-kept={safeKept}");

            // P0-2 部分成功语义：篡改 CRC 后解压应明确失败，并可统计已写入文件数。
            var crcZip = Path.Combine(root, "损坏包.zip");
            using (var fs = File.Create(crcZip))
            using (var za = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (var (name, text) in new[] { ("first.txt", "AAAA"), ("second.txt", "BBBB") })
                {
                    using var w = new StreamWriter(
                        za.CreateEntry(name, System.IO.Compression.CompressionLevel.NoCompression).Open(),
                        Encoding.ASCII);
                    w.Write(text);
                }
            }
            var raw = await File.ReadAllBytesAsync(crcZip);
            var needle = Encoding.ASCII.GetBytes("BBBB");
            var hit = -1;
            for (var i = 0; i <= raw.Length - needle.Length; i++)
            {
                if (Enumerable.Range(0, needle.Length).All(j => raw[i + j] == needle[j])) { hit = i; break; }
            }
            if (hit >= 0) raw[hit] = (byte)'C';
            await File.WriteAllBytesAsync(crcZip, raw);
            var crcOut = Path.Combine(root, "损坏解压");
            var crcResult = await ExtractAsync(crcZip, crcOut, null, null, null);
            var crcWritten = Directory.Exists(crcOut)
                ? Directory.EnumerateFiles(crcOut, "*", SearchOption.AllDirectories).Count() : 0;
            log.AppendLine($"partial-crc: ok={!crcResult.Success} crc-error={crcResult.IsCrcError} written={crcWritten}");

            // 取消语义：预先取消应直接判定为 Canceled，不算失败，也不留下压缩包。
            var cancelArchive = Path.Combine(root, "取消测试.zip");
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                var canceledCreate = await CreateAsync(new CreateOptions(
                    cancelArchive, new[] { srcFile }, "zip", 5, null, null), null, cts.Token);
                log.AppendLine($"cancel-create: canceled={canceledCreate.Canceled} success={canceledCreate.Success} no-file={!File.Exists(cancelArchive)}");

                var cancelOut = Path.Combine(root, "取消解压");
                var canceledExtract = await ExtractAsync(firstVolume, cancelOut, "P@ssw0rd!", null, null, null, cts.Token);
                var cancelWritten = Directory.Exists(cancelOut)
                    ? Directory.EnumerateFiles(cancelOut, "*", SearchOption.AllDirectories).Count() : 0;
                log.AppendLine($"cancel-extract: canceled={canceledExtract.Canceled} success={canceledExtract.Success} written={cancelWritten}");
            }
        }
        catch (Exception ex)
        {
            log.AppendLine("EXCEPTION: " + ex);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
        return log.ToString();
    }
}
