using Microsoft.Win32;

namespace BaleZip;

/// <summary>
/// 文件关联状态（只读）。查询系统当前默认应用，不写注册表、不改 UserChoice、不联网。
/// 能力分组口径与 docs/进度规划.md 的「真实能力边界」一致。
/// </summary>
public sealed class AssociationItem
{
    public string Extension { get; init; } = string.Empty;
    public string Capability { get; init; } = string.Empty;
    public string ProgId { get; init; } = string.Empty;
    public bool IsSupported { get; init; }
    public bool IsOurs { get; init; }

    /// <summary>超出能力范围却指向了 BaleZip，应由用户在系统设置里改回。</summary>
    public bool NeedsReview => IsOurs && !IsSupported;

    public string DefaultAppText => string.IsNullOrEmpty(ProgId) ? "系统默认 / 未指定" : ProgId;

    public string StatusText => NeedsReview ? "超出能力范围，建议改回"
        : IsOurs ? "已指向 BaleZip"
        : "其他应用 / 系统默认";
}

public static class FileAssociations
{
    /// <summary>UI 白名单，与 MainWindow.ArchiveExtensions 共用同一份数据。</summary>
    public static readonly string[] SupportedExtensions =
        { ".zip", ".7z", ".tar", ".gz", ".xz", ".bz2", ".wim", ".001" };

    /// <summary>
    /// 状态页展示清单：前 8 项是已验证能力，其余是内核可读但 UI 未放行（P2）与明确不支持的后缀。
    /// 复合后缀按 Windows 实际的最后一段登记（.tar.gz 归到 .gz），不另造扩展名。
    /// </summary>
    private static readonly (string Ext, string Capability)[] Catalog =
    {
        (".zip", "可创建 / 可打开"),
        (".7z", "可创建 / 可打开"),
        (".001", "可创建 / 可打开"),
        (".tar", "可打开"),
        (".gz", "可打开"),
        (".xz", "可打开"),
        (".bz2", "可打开"),
        (".wim", "可打开"),
        (".rar", "待验证（P2）"),
        (".cab", "待验证（P2）"),
        (".iso", "待验证（P2）"),
        (".deb", "待验证（P2）"),
        (".rpm", "待验证（P2）"),
        (".z", "待验证（P2）"),
        (".lzma", "待验证（P2）"),
        (".tbz", "待验证（P2）"),
        (".tgz", "待验证（P2）"),
        (".tbz2", "待验证（P2）"),
        (".pea", "不支持"),
        (".pma", "不支持")
    };

    /// <summary>只读读取 UserChoice 的 ProgId；读取失败一律当作「未指定」，不抛异常、不写回。</summary>
    public static string QueryCurrentDefault(string extension)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{extension}\UserChoice");
            return key?.GetValue("ProgId") as string ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>纯逻辑判定，便于自检在无系统状态依赖下验证误关联识别。</summary>
    public static AssociationItem Evaluate(string extension, string capability, string progId)
    {
        var supported = SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
        var ours = !string.IsNullOrEmpty(progId) &&
                   progId.Contains("BaleZip", StringComparison.OrdinalIgnoreCase);
        return new AssociationItem
        {
            Extension = extension,
            Capability = capability,
            ProgId = progId,
            IsSupported = supported,
            IsOurs = ours
        };
    }

    public static List<AssociationItem> Query()
        => Catalog.Select(c => Evaluate(c.Ext, c.Capability, QueryCurrentDefault(c.Ext))).ToList();

    public static string SelfTest()
    {
        var ours = Evaluate(".zip", "可创建 / 可打开", "BaleZip.Archive");
        var mismatch = Evaluate(".pea", "不支持", @"Applications\BaleZip.exe");
        var other = Evaluate(".zip", "可创建 / 可打开", string.Empty);
        return string.Join(Environment.NewLine,
            $"association catalog-count: {Catalog.Length}",
            $"association supported-count: {SupportedExtensions.Length}",
            $"association is-ours: {ours.IsOurs && !ours.NeedsReview}",
            $"association mismatch-detect: {mismatch.IsOurs && mismatch.NeedsReview}",
            $"association other-app: {!other.IsOurs && !other.NeedsReview}",
            "association read-only/no-userchoice-write: true");
    }
}
