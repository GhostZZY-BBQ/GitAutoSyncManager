using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GasM.Core.Update;
using GasM.Tests.Framework;

namespace GasM.Tests.Tests;

/// <summary>
/// 完整性校验测试：全部用真实 ZipArchive 构造的 ZIP 与真实 SHA256 计算，
/// 覆盖有效包/损坏包/截断包/SHA256 不符/大小不符/空文件与 SHA256 声明提取多格式。
/// 核心原则：HTTP 下载成功不等于文件完整——校验必须能识破每一种损坏形态。
/// </summary>
public sealed class UpdateIntegrityTests : IDisposable
{
    private readonly string _dir;

    public UpdateIntegrityTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "gasM-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string WriteTemp(string name, byte[] content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    /// <summary>构造真实 ZIP（stored 存储模式，数据原样可见，便于精确破坏）。</summary>
    private static byte[] BuildZip(params (string Name, string Content)[] entries)
    {
        using MemoryStream ms = new();
        using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string content) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
                using Stream s = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                s.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    /// <summary>构造真实 ZIP（deflate 压缩，贴近真实更新包；压缩数据损坏可被结构校验识破）。</summary>
    private static byte[] BuildDeflateZip(params (string Name, string Content)[] entries)
    {
        using MemoryStream ms = new();
        using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string content) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using Stream s = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                s.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    [Test]
    public void Verify_ValidZip_Passes()
    {
        byte[] zip = BuildZip(("GasM.App.exe", "new app payload"), ("data/extra.txt", "extra"));
        string path = WriteTemp("valid.zip", zip);

        UpdateVerificationResult result = UpdateIntegrity.Verify(path, zip.Length, null, isZip: true);

        Assert.True(result.Passed, result.Error ?? "");
        Assert.Equal((long)zip.Length, result.VerifiedBytes);
        Assert.Null(result.Error);
    }

    [Test]
    public void Verify_CorruptedZipData_Fails()
    {
        // 真实更新包为 deflate 压缩。.NET 对 stored（NoCompression）条目读取时不校验 CRC，
        // 故构造 deflate 包并破坏压缩数据段首字节——读取条目时 deflate 流损坏必须抛异常。
        byte[] zip = BuildDeflateZip(("GasM.App.exe", new string('A', 4096)));

        // 解析本地文件头定位压缩数据段：30 字节固定头 + 文件名 + 扩展字段
        int fnamelen = BitConverter.ToUInt16(zip, 26);
        int extralen = BitConverter.ToUInt16(zip, 28);
        int compressedSize = BitConverter.ToInt32(zip, 18);
        int dataStart = 30 + fnamelen + extralen;
        Assert.True(compressedSize > 0, "deflate 包应含压缩数据");
        Assert.True(dataStart + compressedSize <= zip.Length, "压缩数据段应落在文件范围内");

        zip[dataStart] = (byte)(zip[dataStart] ^ 0xFF); // 破坏压缩流首字节
        string path = WriteTemp("corrupt.zip", zip);

        UpdateVerificationResult result = UpdateIntegrity.Verify(path, null, null, isZip: true);

        Assert.False(result.Passed, "压缩数据损坏的 ZIP 必须校验失败");
        Assert.NotNull(result.Error);
    }

    [Test]
    public void Verify_TruncatedZip_Fails()
    {
        byte[] zip = BuildZip(("GasM.App.exe", new string('B', 2048)));
        byte[] truncated = zip[..(zip.Length - 40)]; // 截断尾部（中央目录受损）
        string path = WriteTemp("truncated.zip", truncated);

        UpdateVerificationResult result = UpdateIntegrity.Verify(path, null, null, isZip: true);

        Assert.False(result.Passed, "截断的 ZIP 必须校验失败");
        Assert.NotNull(result.Error);
    }

    [Test]
    public void Verify_NotAZip_Fails()
    {
        string path = WriteTemp("fake.zip", Encoding.UTF8.GetBytes("<html>gateway junk</html>"));
        UpdateVerificationResult result = UpdateIntegrity.Verify(path, null, null, isZip: true);
        Assert.False(result.Passed, "非 ZIP 内容必须校验失败");
    }

    [Test]
    public void Verify_Sha256_Mismatch_Fails()
    {
        byte[] zip = BuildZip(("GasM.App.exe", "payload"));
        string path = WriteTemp("sha.zip", zip);
        string realHash = Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
        string wrongHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("other"))).ToLowerInvariant();

        UpdateVerificationResult okResult = UpdateIntegrity.Verify(path, null, realHash, isZip: true);
        Assert.True(okResult.Passed, okResult.Error ?? "");

        UpdateVerificationResult badResult = UpdateIntegrity.Verify(path, null, wrongHash, isZip: true);
        Assert.False(badResult.Passed, "SHA256 不符必须校验失败");
        Assert.Contains("SHA256", badResult.Error ?? "");
    }

    [Test]
    public void Verify_SizeMismatch_Fails()
    {
        byte[] zip = BuildZip(("GasM.App.exe", "payload"));
        string path = WriteTemp("size.zip", zip);
        UpdateVerificationResult result = UpdateIntegrity.Verify(path, zip.Length + 100, null, isZip: true);
        Assert.False(result.Passed);
        Assert.Contains("大小不符", result.Error ?? "");
    }

    [Test]
    public void Verify_EmptyFile_Fails()
    {
        string path = WriteTemp("empty.bin", Array.Empty<byte>());
        UpdateVerificationResult result = UpdateIntegrity.Verify(path, null, null, isZip: false);
        Assert.False(result.Passed, "0 字节文件必须校验失败");
    }

    [Test]
    public void Verify_MissingFile_Fails()
    {
        UpdateVerificationResult result = UpdateIntegrity.Verify(Path.Combine(_dir, "missing.bin"), null, null, isZip: false);
        Assert.False(result.Passed);
    }

    [Test]
    public void Verify_NonZip_SkipsZipStructureCheck()
    {
        // 非 ZIP 资源（如 EXE）：不做 ZIP 结构校验，其余照常
        byte[] payload = Encoding.UTF8.GetBytes("MZ-fake-executable");
        string path = WriteTemp("app.exe", payload);
        UpdateVerificationResult result = UpdateIntegrity.Verify(path, payload.Length, null, isZip: false);
        Assert.True(result.Passed, result.Error ?? "");
    }

    // ---------- SHA256 声明提取（发布说明约定格式） ----------

    [Test]
    public void TryGetDeclaredSha256_ExtractsCommonFormats()
    {
        const string hex = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        Assert.True(UpdateIntegrity.TryGetDeclaredSha256($"Release notes.\nSHA256: {hex}", out string v1));
        Assert.Equal(hex, v1);

        Assert.True(UpdateIntegrity.TryGetDeclaredSha256($"- sha-256: {hex.ToUpperInvariant()}", out string v2));
        Assert.Equal(hex, v2, "提取结果应统一为小写");

        Assert.True(UpdateIntegrity.TryGetDeclaredSha256($"校验值 SHA256={hex} （安装包）", out string v3));
        Assert.Equal(hex, v3);

        Assert.True(UpdateIntegrity.TryGetDeclaredSha256($"checksum sha256(app.zip) {hex}", out _),
            "键名含 sha256 变体也应识别");
    }

    [Test]
    public void TryGetDeclaredSha256_RejectsMissingOrInvalid()
    {
        Assert.False(UpdateIntegrity.TryGetDeclaredSha256(null, out _));
        Assert.False(UpdateIntegrity.TryGetDeclaredSha256("", out _));
        Assert.False(UpdateIntegrity.TryGetDeclaredSha256("no hash here", out _));
        Assert.False(UpdateIntegrity.TryGetDeclaredSha256("SHA256: too-short", out _), "不足 64 位十六进制应拒绝");
        Assert.False(UpdateIntegrity.TryGetDeclaredSha256("SHA256: " + new string('g', 64), out _), "非十六进制应拒绝");
        Assert.False(UpdateIntegrity.TryGetDeclaredSha256("MD5: d41d8cd98f00b204e9800998ecf8427e", out _),
            "其他摘要算法不得误认为 SHA256");
    }

}
