using System.Security.Cryptography;

namespace HMOL.Core.IO;

/// <summary>
/// 覆写后删除：先把文件内容整份用随机字节盖一遍，再删掉。
/// 用于补丁包这类「用完就不该留在盘上」的一次性文件，避免被 undelete 类工具直接捞回原文件。
/// </summary>
public static class FileShredder
{
    private const int BufferSize = 64 * 1024;

    /// <summary>抹掉文件；覆写失败也退回普通删除，仍失败则安静放弃（不抛）。</summary>
    public static void TryShred(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            if (!File.Exists(path)) return;

            File.SetAttributes(path, FileAttributes.Normal);

            var length = new FileInfo(path).Length;

            if (length > 0)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);

                var buffer = new byte[BufferSize];
                long written = 0;

                while (written < length)
                {
                    RandomNumberGenerator.Fill(buffer);

                    var chunk = (int)Math.Min(buffer.Length, length - written);

                    stream.Write(buffer, 0, chunk);
                    written += chunk;
                }

                stream.Flush(flushToDisk: true);
            }

            File.Delete(path);
        }
        catch
        {
            try { File.Delete(path); }
            catch
            {
                // 被占用就放弃，下一次（退出 / 超时）还会再试
            }
        }
    }
}
