namespace BaleZip;

public enum ExtractConflictAction
{
    Overwrite,
    Skip,
    Rename
}

public sealed record ExtractConflict(string EntryPath, string TargetPath, string DisplayName);

public sealed record ExtractConflictPlan(
    List<ExtractConflict> Conflicts,
    HashSet<string> ReservedKeys);

/// <summary>
/// 解压前的同名冲突预判与落盘决策（纯逻辑，不依赖 UI）。
/// 目标路径键统一规范到目标目录内的绝对路径，兼容 7-Zip SDK 回调给出的相对或绝对路径。
/// </summary>
public static class ExtractConflictPolicy
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>返回条目路径不安全的原因；安全时返回空串。</summary>
    public static string UnsafeReason(string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath)) return "空路径";
        var sep = Path.DirectorySeparatorChar;
        var normalized = entryPath.Replace('\\', sep).Replace('/', sep);
        // 在 TrimStart 之前判别根路径、UNC 与盘符绝对路径。
        if (normalized[0] == sep)
            return normalized.Length >= 2 && normalized[1] == sep ? "UNC 绝对路径" : "根绝对路径";
        if (normalized.Length >= 2 && char.IsLetter(normalized[0]) && normalized[1] == ':')
            return "绝对路径";
        if (normalized.Contains(':')) return "包含数据流分隔符";
        var relative = normalized.TrimStart(sep);
        if (relative.Length == 0) return "空路径";
        foreach (var segment in relative.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.EndsWith('.') || segment.EndsWith(' ')) return "结尾带点或空格";
            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "包含非法文件名字符";
            var dot = segment.IndexOf('.');
            var stem = dot >= 0 ? segment[..dot] : segment;
            if (ReservedDeviceNames.Contains(stem)) return "保留设备名";
        }
        return string.Empty;
    }

    /// <summary>把压缩包条目相对路径安全地映射到目标目录内；不安全或越界时返回空串。</summary>
    public static string SafeTargetPath(string outputDir, string entryPath)
    {
        if (UnsafeReason(entryPath).Length > 0) return string.Empty;
        var sep = Path.DirectorySeparatorChar;
        var relative = entryPath.Replace('\\', sep).Replace('/', sep).TrimStart(sep);
        var root = Path.GetFullPath(outputDir);
        string full;
        try { full = Path.GetFullPath(Path.Combine(root, relative)); }
        catch { return string.Empty; }
        var prefix = root.TrimEnd(sep, Path.AltDirectorySeparatorChar) + sep;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : string.Empty;
    }

    /// <summary>判断回调给出的路径是否落在目标目录内（兼容相对路径与绝对路径）。</summary>
    public static bool IsInsideOutput(string? rawPath, string outputDir)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        try
        {
            var root = Path.GetFullPath(outputDir).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(rawPath!);
            var prefix = root + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || full.Equals(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>判断路径是否落在系统临时目录内（用于跳过冲突时的安全丢弃文件）。</summary>
    public static bool IsInsideTemp(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(path!);
            return full.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>把 FileExists 事件给的路径统一成目标目录内的绝对大写键。</summary>
    public static string NormalizeKey(string rawPath, string outputDir)
    {
        var root = Path.GetFullPath(outputDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var raw = (rawPath ?? string.Empty).Trim();
        var full = Path.GetFullPath(raw);
        var prefix = root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && !full.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            var relative = raw.Replace('/', Path.DirectorySeparatorChar)
                              .TrimStart(Path.DirectorySeparatorChar);
            full = Path.GetFullPath(Path.Combine(root, relative));
        }
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
    }

    /// <summary>扫描本次要解压的条目，返回已存在目标与全部目标路径键集合。</summary>
    public static ExtractConflictPlan Analyze(IEnumerable<string> entryPaths, string outputDir)
    {
        var root = Path.GetFullPath(outputDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<(string Entry, string Target)>();
        foreach (var entry in entryPaths)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            if (entry!.TrimEnd('/', '\\').Length == 0) continue; // 目录条目不触发覆盖
            var target = SafeTargetPath(outputDir, entry);
            if (target.Length == 0) continue;
            var key = NormalizeKey(target, outputDir);
            if (!reserved.Add(key)) continue; // 同一目标只提示一次
            normalized.Add((entry, target));
        }
        var conflicts = new List<ExtractConflict>();
        foreach (var (entry, target) in normalized)
        {
            if (!File.Exists(target) && !Directory.Exists(target)) continue;
            var relative = target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? target[(root.Length + 1)..]
                : Path.GetFileName(target);
            conflicts.Add(new ExtractConflict(entry, target, relative));
        }
        return new ExtractConflictPlan(conflicts, reserved);
    }

    /// <summary>为冲突文件生成「名称 (2)」形式的不冲突路径；成功时把它登记进 reserved，避免包内互相撞名。</summary>
    public static string? RenameTarget(string targetPath, HashSet<string> reservedKeys, string outputDir)
    {
        var dir = Path.GetDirectoryName(targetPath) ?? Path.GetFullPath(outputDir);
        var stem = Path.GetFileNameWithoutExtension(targetPath);
        var ext = Path.GetExtension(targetPath);
        for (var n = 2; n < 1000; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (File.Exists(candidate) || Directory.Exists(candidate)) continue;
            var key = NormalizeKey(candidate, outputDir);
            if (!reservedKeys.Add(key)) continue;
            return candidate;
        }
        return null;
    }

    /// <summary>按用户选择计算每个冲突的最终落盘路径；null 表示跳过。</summary>
    public static string? Decide(ExtractConflict conflict, ExtractConflictAction action,
        HashSet<string> reservedKeys, string outputDir)
        => action switch
        {
            ExtractConflictAction.Overwrite => conflict.TargetPath,
            ExtractConflictAction.Skip => null,
            ExtractConflictAction.Rename => RenameTarget(conflict.TargetPath, reservedKeys, outputDir),
            _ => null
        };

    public static string SelfTest()
    {
        var root = Path.Combine(Path.GetTempPath(), "BaleZip-ConflictPolicy-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            var existing = Path.Combine(root, "report.txt");
            File.WriteAllText(existing, "old");
            var plan = Analyze(new[] { "report.txt", "sub/new.txt", "../escape.txt" }, root);
            var blocked = plan.Conflicts.Count == 1
                && plan.Conflicts[0].TargetPath.Equals(existing, StringComparison.OrdinalIgnoreCase)
                && plan.ReservedKeys.Count == 2; // 越界条目被拒绝
            var renamed = Decide(plan.Conflicts[0], ExtractConflictAction.Rename, plan.ReservedKeys, root);
            var renameOk = renamed is not null
                && renamed.Equals(Path.Combine(root, "report (2).txt"), StringComparison.OrdinalIgnoreCase)
                && plan.ReservedKeys.Contains(NormalizeKey(renamed, root));
            var skipOk = Decide(plan.Conflicts[0], ExtractConflictAction.Skip, plan.ReservedKeys, root) is null;
            var overwriteOk = Decide(plan.Conflicts[0], ExtractConflictAction.Overwrite, plan.ReservedKeys, root)
                == existing;
            var keyOk = NormalizeKey("report.txt", root) == NormalizeKey(existing, root)
                && NormalizeKey(existing.ToUpperInvariant(), root) == NormalizeKey(existing, root);
            var unsafeNames = new[]
            {
                "../escape.txt", "..\\escape.txt", "C:\\Windows\\evil.txt",
                "\\\\server\\share\\evil.txt", "/abs/evil.txt",
                "CON.txt", "sub\\NUL", "COM1.log", "PRN",
                "a.txt:stream", "trail.", "trail ", "sub\\bad?.txt"
            };
            var unsafeBlocked = unsafeNames.All(p => UnsafeReason(p).Length > 0 && SafeTargetPath(root, p).Length == 0);
            var safeAllowed = SafeTargetPath(root, "中文 目录/文件 (2).txt")
                .Equals(Path.Combine(root, "中文 目录", "文件 (2).txt"), StringComparison.OrdinalIgnoreCase);
            var insideOk = IsInsideOutput(Path.Combine(root, "a", "b.txt"), root)
                && !IsInsideOutput(Path.Combine(Path.GetTempPath(), "outside.txt"), root)
                && IsInsideTemp(Path.Combine(Path.GetTempPath(), "drop.tmp"));
            return $"conflict-policy: blocked={blocked} rename={renameOk} skip={skipOk} overwrite={overwriteOk} key={keyOk} unsafe-blocked={unsafeBlocked} safe-allowed={safeAllowed} inside={insideOk}";
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }
}
