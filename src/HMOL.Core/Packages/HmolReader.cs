using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HMOL.Core.Localization;

namespace HMOL.Core.Packages;

/// <summary>.hmol 容器的明文头部（不加密，便于展示包名 / 版本 / 大小）。</summary>
public sealed class HmolHeader
{
    [JsonPropertyName("format")] public string Format { get; set; } = string.Empty;

    [JsonPropertyName("version")] public int Version { get; set; }

    [JsonPropertyName("package")] public string Package { get; set; } = string.Empty;

    [JsonPropertyName("packageVersion")] public string PackageVersion { get; set; } = string.Empty;

    [JsonPropertyName("title")] public string? Title { get; set; }

    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("payload")] public HmolPayload Payload { get; set; } = new();

    [JsonPropertyName("crypto")] public HmolCrypto Crypto { get; set; } = new();
}

/// <summary>载荷描述：类型、明文字节数与 SHA-256。</summary>
public sealed class HmolPayload
{
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;

    [JsonPropertyName("size")] public long Size { get; set; }

    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("entryCount")] public int EntryCount { get; set; }
}

/// <summary>加密参数：算法、KDF、盐、nonce 与标签长度。</summary>
public sealed class HmolCrypto
{
    [JsonPropertyName("algorithm")] public string Algorithm { get; set; } = string.Empty;

    [JsonPropertyName("kdf")] public string Kdf { get; set; } = string.Empty;

    [JsonPropertyName("salt")] public string Salt { get; set; } = string.Empty;

    [JsonPropertyName("iv")] public string Iv { get; set; } = string.Empty;

    [JsonPropertyName("tagLength")] public int TagLength { get; set; }

    [JsonPropertyName("info")] public string Info { get; set; } = string.Empty;
}

/// <summary>
/// .hmol 包读取器：识别魔数、解密载荷、校验 SHA-256。
/// <para>
/// 布局：<c>magic(8) + formatVersion(2) + flags(2) + headerLength(4) + headerJson + ciphertext + tag(16)</c>，
/// 全部小端序；AES-256-GCM 的 AAD 是文件里原样的 headerJson 字节。
/// </para>
/// <para>
/// 解密后就是普通 zip，直接交给现有的解压 / 安装链路。
/// </para>
/// </summary>
public static class HmolReader
{
    private const int TagLength = 16;
    private const ushort FormatVersion = 1;
    private const string KdfInfo = "HMOLPKG/v1/payload";

    /// <summary>共享主密钥（32 字节，十六进制）。不常驻成字节数组，每次解密临时解析并清零。</summary>
    private const string MasterKeyHex = "8E2B823836FF0A1257DA8BFE6D68585078127B1FB99E933F41A0A655901049D3";

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("HMOLPKG\0");

    /// <summary>按文件头判断是不是 .hmol（不只看扩展名）。</summary>
    public static bool IsHmol(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;

            using var stream = File.OpenRead(path);

            Span<byte> head = stackalloc byte[8];
            if (stream.Read(head) < head.Length) return false;

            return head.SequenceEqual(Magic);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>只读明文头部（不校验密文），用于展示包名与版本。</summary>
    public static HmolHeader ReadHeader(string path)
    {
        var raw = File.ReadAllBytes(path);
        var header = Deserialize(GetHeaderBytes(raw));

        if (header.Version != FormatVersion)
            throw new InvalidDataException(Loc.F("不支持的包格式版本：{0}", header.Version));

        return header;
    }

    /// <summary>解密到指定 zip 文件。失败抛 <see cref="InvalidDataException"/>，信息可直接展示给用户。</summary>
    public static HmolHeader DecryptTo(string hmolPath, string outputZipPath)
    {
        var raw = ReadAllBytesExclusive(hmolPath);
        var headerBytes = GetHeaderBytes(raw);
        var header = Deserialize(headerBytes);

        if (header.Version != FormatVersion)
            throw new InvalidDataException(Loc.F("不支持的包格式版本：{0}", header.Version));

        if (!string.Equals(header.Crypto.Algorithm, "AES-256-GCM", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Loc.F("不支持的加密算法：{0}", header.Crypto.Algorithm));

        if (header.Crypto.TagLength != TagLength)
            throw new InvalidDataException(Loc.T("包头的标签长度不是 16 字节"));

        byte[] salt;
        byte[] iv;

        try
        {
            salt = Convert.FromBase64String(header.Crypto.Salt);
            iv = Convert.FromBase64String(header.Crypto.Iv);
        }
        catch (FormatException)
        {
            throw new InvalidDataException(Loc.T("包头的加密参数不是合法的 base64"));
        }

        if (salt.Length != 32) throw new InvalidDataException(Loc.T("包头的盐长度不是 32 字节"));
        if (iv.Length != 12) throw new InvalidDataException(Loc.T("包头的随机数长度不是 12 字节"));

        var headerLength = (int)BitConverter.ToUInt32(raw, 12);
        var start = 16 + headerLength;
        var cipherLength = raw.Length - start - TagLength;

        if (cipherLength < 0 || cipherLength != header.Payload.Size)
            throw new InvalidDataException(Loc.F("包内容长度不符：头部记录 {0} 字节，实际 {1} 字节",
                header.Payload.Size, cipherLength));

        var key = DerivePayloadKey(salt);

        try
        {
            var cipher = raw.AsSpan(start, cipherLength).ToArray();
            var tag = raw.AsSpan(raw.Length - TagLength, TagLength).ToArray();
            var plain = new byte[cipherLength];

            try
            {
                using var aes = new AesGcm(key, TagLength);
                aes.Decrypt(iv, cipher, tag, plain, headerBytes);
            }
            catch (CryptographicException)
            {
                throw new InvalidDataException(Loc.T("包已损坏或被修改，请重新下载"));
            }

            if (!string.Equals(Convert.ToHexString(SHA256.HashData(plain)), header.Payload.Sha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Loc.T("解出的内容与包记录不一致，请重新下载"));

            var directory = Path.GetDirectoryName(Path.GetFullPath(outputZipPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            File.WriteAllBytes(outputZipPath, plain);

            return header;
        }
        finally
        {
            // 派生密钥用完即擦，不在内存里长留
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>每次解密临时解析主密钥、派生载荷密钥，主密钥字节随即清零。</summary>
    private static byte[] DerivePayloadKey(byte[] salt)
    {
        var master = Convert.FromHexString(MasterKeyHex);

        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, salt, Encoding.UTF8.GetBytes(KdfInfo));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(master);
        }
    }

    /// <summary>独占读取：解密期间不允许别的进程同时打开这个包。</summary>
    private static byte[] ReadAllBytesExclusive(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None,
            64 * 1024, FileOptions.SequentialScan);

        var length = stream.Length;

        if (length > int.MaxValue) throw new InvalidDataException(Loc.T("文件太大，无法处理"));

        var buffer = new byte[length];
        var read = 0;

        while (read < buffer.Length)
        {
            var count = stream.Read(buffer, read, buffer.Length - read);

            if (count <= 0) throw new InvalidDataException(Loc.T("文件被截断，请重新下载"));

            read += count;
        }

        return buffer;
    }

    private static HmolHeader Deserialize(byte[] headerBytes)
    {
        HmolHeader? header;

        try
        {
            header = JsonSerializer.Deserialize<HmolHeader>(headerBytes);
        }
        catch (JsonException)
        {
            throw new InvalidDataException(Loc.T("包头不是合法的 JSON"));
        }

        if (header is null) throw new InvalidDataException(Loc.T("包头不是合法的 JSON"));

        if (!string.Equals(header.Format, "HMOLPKG", StringComparison.Ordinal))
            throw new InvalidDataException(Loc.T("不是 HMOL 包：包头标识不符"));

        return header;
    }

    /// <summary>校验容器头并取出原始 headerJson 字节（后面直接当 AAD 用）。</summary>
    private static byte[] GetHeaderBytes(byte[] raw)
    {
        if (raw.Length < 16 + TagLength) throw new InvalidDataException(Loc.T("文件太短，可能下载不完整"));

        if (!raw.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException(Loc.T("不是 HMOL 包：文件头标识不符"));

        if (BitConverter.ToUInt16(raw, 8) != FormatVersion)
            throw new InvalidDataException(Loc.T("不支持的包格式版本，请更新启动器"));

        if (BitConverter.ToUInt16(raw, 10) != 0)
            throw new InvalidDataException(Loc.T("不支持的包标志，请更新启动器"));

        var headerLength = BitConverter.ToUInt32(raw, 12);

        if (headerLength < 2 || headerLength > 1024 * 1024)
            throw new InvalidDataException(Loc.T("包头长度非法，文件可能损坏"));

        if (raw.Length < 16L + headerLength + TagLength)
            throw new InvalidDataException(Loc.T("文件被截断，请重新下载"));

        return raw.AsSpan(16, (int)headerLength).ToArray();
    }
}
