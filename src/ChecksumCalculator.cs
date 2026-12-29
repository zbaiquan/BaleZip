using System.Security.Cryptography;
using System.Text;

namespace BaleZip;

/// <summary>校验和窗口勾选的算法组合；默认全选，与常见压缩工具的「校验和信息」一致。</summary>
public sealed class ChecksumAlgorithms
{
    public bool Crc32 { get; set; } = true;
    public bool Sha1 { get; set; } = true;
    public bool Sha256 { get; set; } = true;
    public bool Md5 { get; set; } = true;

    public bool AnyEnabled => Crc32 || Sha1 || Sha256 || Md5;
}

/// <summary>单个文件的哈希计算结果；Error 非空表示读取失败。</summary>
public sealed class ChecksumRow
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Error { get; set; } = "";
    public string Crc32 { get; set; } = "";
    public string Sha1 { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Md5 { get; set; } = "";
}

/// <summary>
/// 纯本地、单遍流式计算文件哈希：CRC32（IEEE 802.3，自实现）+ SHA-1 / SHA-256 / MD5（.NET 自带）。
/// 不联网、不起子进程、只读取文件，不修改源文件。
/// </summary>
public static class ChecksumCalculator
{
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    internal static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    public static string ComputeCrc32Hex(Stream stream, CancellationToken ct = default)
    {
        uint crc = 0xFFFFFFFFu;
        var buffer = new byte[81920];
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            crc = UpdateCrc32(crc, buffer.AsSpan(0, n));
        }
        return (crc ^ 0xFFFFFFFFu).ToString("x8");
    }

    public static async Task<ChecksumRow> ComputeFileAsync(
        string path, ChecksumAlgorithms algorithms, CancellationToken ct = default)
    {
        var row = new ChecksumRow { Path = path, Name = Path.GetFileName(path) };
        try
        {
            await using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, true);
            using var sha1 = algorithms.Sha1 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
            using var sha256 = algorithms.Sha256 ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            using var md5 = algorithms.Md5 ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
            uint crc = 0xFFFFFFFFu;
            var buffer = new byte[81920];
            int n;
            while ((n = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                var span = buffer.AsSpan(0, n);
                if (algorithms.Crc32) crc = UpdateCrc32(crc, span);
                sha1?.AppendData(span);
                sha256?.AppendData(span);
                md5?.AppendData(span);
            }
            if (algorithms.Crc32) row.Crc32 = (crc ^ 0xFFFFFFFFu).ToString("x8");
            if (sha1 is not null) row.Sha1 = Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant();
            if (sha256 is not null) row.Sha256 = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
            if (md5 is not null) row.Md5 = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex)
        {
            row.Error = ex.Message;
        }
        return row;
    }

    /// <summary>纯逻辑自检：CRC32 标准向量、.NET 哈希一致性与勾选生效，全程不联网。</summary>
    public static async Task<string> SelfTestAsync()
    {
        var lines = new List<string>();
        var data = Encoding.ASCII.GetBytes("123456789");
        using (var ms = new MemoryStream(data))
            lines.Add($"checksum crc32-vector: {ComputeCrc32Hex(ms) == "cbf43926"}");
        var tmp = Path.Combine(Path.GetTempPath(), "BaleZip-Checksum-SelfTest-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            File.WriteAllBytes(tmp, data);
            var all = await ComputeFileAsync(tmp, new ChecksumAlgorithms());
            lines.Add($"checksum crc32-file: {all.Crc32 == "cbf43926"}");
            lines.Add($"checksum sha256-match: {all.Sha256 == Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()}");
            lines.Add($"checksum sha1-length: {all.Sha1.Length == 40}");
            lines.Add($"checksum md5-length: {all.Md5.Length == 32}");
            var crcOnly = await ComputeFileAsync(tmp, new ChecksumAlgorithms
            {
                Crc32 = true, Sha1 = false, Sha256 = false, Md5 = false
            });
            lines.Add($"checksum selective-algorithms: {crcOnly.Crc32 == all.Crc32 && crcOnly.Sha1.Length == 0 && crcOnly.Sha256.Length == 0 && crcOnly.Md5.Length == 0}");
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
        return string.Join(Environment.NewLine, lines);
    }
}
