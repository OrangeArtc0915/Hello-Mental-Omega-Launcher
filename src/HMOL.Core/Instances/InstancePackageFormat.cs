using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.Localization;

namespace HMOL.Core.Instances;

/// <summary>.HMOLp 实例包的文件头（JSON），导入时据此识别格式与版本。</summary>
public sealed class InstancePackageHeader
{
    [JsonPropertyName("format")] public string Format { get; set; } = InstancePackageFormat.FormatName;

    [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; } = InstancePackageFormat.FormatVersion;

    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;

    [JsonPropertyName("instanceId")] public string InstanceId { get; set; } = string.Empty;

    [JsonPropertyName("exportDate")] public DateTime ExportDate { get; set; } = DateTime.Now;

    [JsonPropertyName("payload")] public string Payload { get; set; } = "zip";

    [JsonPropertyName("compression")] public string Compression { get; set; } = "optimal";

    [JsonPropertyName("gameFilesCount")] public int GameFilesCount { get; set; }

    [JsonPropertyName("totalSizeBytes")] public long TotalSizeBytes { get; set; }
}

/// <summary>
/// HMOL 专有实例包格式（.HMOLp）：
/// <c>MAGIC(8) + headerLength(4 LE) + header JSON + ZIP payload + footer(80)</c>。
/// footer = <c>HMOLPEND(8) + payloadLength(8 LE) + SHA256(payload)(32) + SHA256(header)(32)</c>。
/// ZIP 负载沿用流式压缩，导出不整份读入内存；导入时按文件头识别，不依赖扩展名。
/// </summary>
public static class InstancePackageFormat
{
    public const string Extension = ".HMOLp";
    public const string FormatName = "HMOLp";
    public const int FormatVersion = 1;

    private const int MaxHeaderLength = 1024 * 1024;
    private const int FooterLength = 8 + 8 + 32 + 32;

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("HMOLP\r\n\u001a");
    private static readonly byte[] EndMagic = Encoding.ASCII.GetBytes("HMOLPEND");

    private static readonly JsonSerializerOptions HeaderOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        PropertyNameCaseInsensitive = true
    };

    public static bool HasPackageExtension(string? path)
        => !string.IsNullOrWhiteSpace(path)
           && string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>按文件头判断是不是 .HMOLp 容器（改过扩展名也能识别）。</summary>
    public static bool IsPackageFile(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < Magic.Length + 4 + FooterLength) return false;

            Span<byte> head = stackalloc byte[Magic.Length];
            stream.ReadExactly(head);
            return head.SequenceEqual(Magic);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>写入文件头，返回 header JSON 的 SHA-256。</summary>
    public static byte[] WriteHeader(Stream stream, InstancePackageHeader header)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(header, HeaderOptions);

        stream.Write(Magic);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)json.Length);
        stream.Write(length);
        stream.Write(json);

        return SHA256.HashData(json);
    }

    /// <summary>写入尾部（payload 长度 + payload SHA-256 + header SHA-256）。</summary>
    public static void WriteFooter(Stream stream, long payloadLength, byte[] payloadHash, byte[] headerHash)
    {
        stream.Write(EndMagic);

        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(length, (ulong)payloadLength);
        stream.Write(length);
        stream.Write(payloadHash);
        stream.Write(headerHash);
    }

    /// <summary>打开并校验容器结构，返回可读取 payload 的对象。</summary>
    public static OpenedPackage? Open(string path, out string? error)
    {
        error = null;
        FileStream? file = null;

        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.RandomAccess);
            if (file.Length < Magic.Length + 4 + FooterLength)
            {
                error = Loc.T("文件过小，不是有效的 HMOLp 实例包");
                file.Dispose();
                return null;
            }

            Span<byte> magic = stackalloc byte[Magic.Length];
            file.ReadExactly(magic);
            if (!magic.SequenceEqual(Magic))
            {
                error = Loc.T("文件头不匹配，不是有效的 HMOLp 实例包");
                file.Dispose();
                return null;
            }

            Span<byte> lengthBytes = stackalloc byte[4];
            file.ReadExactly(lengthBytes);
            var headerLength = BinaryPrimitives.ReadUInt32LittleEndian(lengthBytes);
            if (headerLength == 0 || headerLength > MaxHeaderLength
                || Magic.Length + 4L + headerLength + FooterLength > file.Length)
            {
                error = Loc.T("实例包文件头损坏");
                file.Dispose();
                return null;
            }

            var headerBytes = new byte[headerLength];
            file.ReadExactly(headerBytes);

            InstancePackageHeader? header;
            try
            {
                header = JsonSerializer.Deserialize<InstancePackageHeader>(headerBytes, HeaderOptions);
            }
            catch (JsonException)
            {
                error = Loc.T("实例包文件头损坏");
                file.Dispose();
                return null;
            }

            if (header is null)
            {
                error = Loc.T("实例包文件头损坏");
                file.Dispose();
                return null;
            }

            if (!string.Equals(header.Format, FormatName, StringComparison.Ordinal)
                || header.FormatVersion <= 0)
            {
                error = Loc.T("不是受支持的 HMOLp 实例包");
                file.Dispose();
                return null;
            }

            if (header.FormatVersion > FormatVersion)
            {
                error = Loc.F("实例包版本过新（格式版本 {0}，当前支持 {1}），请更新启动器。",
                    header.FormatVersion, FormatVersion);
                file.Dispose();
                return null;
            }

            var payloadOffset = Magic.Length + 4L + headerLength;
            var payloadLength = file.Length - payloadOffset - FooterLength;
            if (payloadLength <= 0)
            {
                error = Loc.T("实例包内容为空");
                file.Dispose();
                return null;
            }

            file.Position = payloadOffset + payloadLength;
            Span<byte> footer = stackalloc byte[FooterLength];
            file.ReadExactly(footer);

            if (!footer[..8].SequenceEqual(EndMagic))
            {
                error = Loc.T("实例包尾部标记缺失，文件可能已损坏");
                file.Dispose();
                return null;
            }

            var footerPayloadLength = (long)BinaryPrimitives.ReadUInt64LittleEndian(footer.Slice(8, 8));
            if (footerPayloadLength != payloadLength)
            {
                error = Loc.T("实例包长度校验失败，文件可能已损坏");
                file.Dispose();
                return null;
            }

            var expectedPayloadHash = footer.Slice(16, 32).ToArray();
            var expectedHeaderHash = footer.Slice(48, 32).ToArray();
            if (!SHA256.HashData(headerBytes).AsSpan().SequenceEqual(expectedHeaderHash))
            {
                error = Loc.T("实例包文件头校验失败，文件可能已损坏");
                file.Dispose();
                return null;
            }

            var payload = new BoundedReadStream(file, payloadOffset, payloadLength, leaveOpen: true);
            return new OpenedPackage(path, file, payload, header, payloadOffset, payloadLength, expectedPayloadHash);
        }
        catch (Exception ex)
        {
            file?.Dispose();
            error = ex.Message;
            return null;
        }
    }

    /// <summary>校验 ZIP payload 的 SHA-256；损坏时返回 false。</summary>
    public static bool VerifyPayload(OpenedPackage package, CancellationToken token = default)
    {
        try
        {
            var actual = ComputeHash(package.FilePath, package.PayloadOffset, package.PayloadLength, token);
            return actual.AsSpan().SequenceEqual(package.PayloadHash);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>计算文件指定区间的 SHA-256（导出写完 ZIP 后回读一遍计算 payload 校验值）。</summary>
    public static byte[] ComputeHash(string path, long offset, long length, CancellationToken token = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        stream.Position = offset;

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        var remaining = length;

        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) break;
            sha.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return sha.GetHashAndReset();
    }

    /// <summary>
    /// 把起始于文件头之后的写入位置映射成「从 0 开始」的可 Seek 写流。
    /// ZipArchive 会把 Central Directory 偏移记成流的绝对位置，直接写在文件头后面会导致 ZIP 内部偏移错位。
    /// </summary>
    internal sealed class OffsetWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _baseOffset;

        public OffsetWriteStream(Stream inner, long baseOffset)
        {
            _inner = inner;
            _baseOffset = baseOffset;
        }

        public override bool CanRead => false;

        public override bool CanSeek => _inner.CanSeek;

        public override bool CanWrite => true;

        public override long Length => Math.Max(0, _inner.Length - _baseOffset);

        public override long Position
        {
            get => _inner.Position - _baseOffset;
            set => _inner.Position = _baseOffset + value;
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => _baseOffset + offset,
                SeekOrigin.Current => _inner.Position + offset,
                SeekOrigin.End => _inner.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            return _inner.Seek(target, SeekOrigin.Begin) - _baseOffset;
        }

        public override void SetLength(long value) => _inner.SetLength(_baseOffset + value);

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);

        protected override void Dispose(bool disposing)
        {
            // 内层文件流由调用方管理，这里不关闭
            base.Dispose(disposing);
        }
    }

    /// <summary>把一个 FileStream 的 payload 区间包装成 0 起始、可 Seek 的只读流，供 ZipArchive 读取。</summary>
    private sealed class BoundedReadStream : Stream
    {
        private readonly FileStream _inner;
        private readonly long _offset;
        private readonly long _length;
        private readonly bool _leaveOpen;
        private long _position;

        public BoundedReadStream(FileStream inner, long offset, long length, bool leaveOpen)
        {
            _inner = inner;
            _offset = offset;
            _length = length;
            _leaveOpen = leaveOpen;
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0 || _position >= _length) return 0;

            var wanted = (int)Math.Min(count, _length - _position);
            _inner.Position = _offset + _position;
            var read = _inner.Read(buffer, offset, wanted);
            _position += read;
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0 || _position >= _length) return 0;

            var wanted = (int)Math.Min(buffer.Length, _length - _position);
            _inner.Position = _offset + _position;
            var read = _inner.Read(buffer[..wanted]);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            _position = Math.Clamp(target, 0, _length);
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>已校验的 .HMOLp 实例包；<see cref="Payload"/> 是内部 ZIP 负载的受限只读视图。</summary>
public sealed class OpenedPackage : IDisposable
{
    private readonly FileStream _file;

    internal OpenedPackage(string filePath, FileStream file, Stream payload, InstancePackageHeader header,
        long payloadOffset, long payloadLength, byte[] payloadHash)
    {
        FilePath = filePath;
        _file = file;
        Payload = payload;
        Header = header;
        PayloadOffset = payloadOffset;
        PayloadLength = payloadLength;
        PayloadHash = payloadHash;
    }

    public string FilePath { get; }

    public InstancePackageHeader Header { get; }

    public Stream Payload { get; }

    public long PayloadOffset { get; }

    public long PayloadLength { get; }

    public byte[] PayloadHash { get; }

    public void Dispose()
    {
        Payload.Dispose();
        _file.Dispose();
    }
}
