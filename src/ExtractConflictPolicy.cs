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
    /// <summary>把压缩包条目相对路径安全地映射到目标目录内；含越界段时返回空串。</summary>
    public static string SafeTargetPath(string outputDir, string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath)) return string.Empty;
        var relative = entryPath.Replace('\\', Path.DirectorySeparatorChar)
                                .Replace('/', Path.DirectorySeparatorChar)
                                .TrimStart(Path.DirectorySeparatorChar);
        if (relative.Length == 0) return string.Empty;
        var root = Path.GetFullPath(outputDir);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : string.Empty;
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
            return $"conflict-policy: blocked={blocked} rename={renameOk} skip={skipOk} overwrite={overwriteOk} key={keyOk}";
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }
}
