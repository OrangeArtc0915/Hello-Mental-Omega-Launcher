using System.IO;
using HMOL.Core.App;

namespace HMOL.Core.Games;

/// <summary>扫描到的本机游戏安装候选。</summary>
public sealed record GameInstallCandidate(GameKind Kind, string Directory);

/// <summary>
/// 扫描本机固定磁盘里的红警 2 / 尤里的复仇 / 心灵终结安装目录，用于设置页「扫描本机游戏目录」
/// 以及实例目录丢失后的重新定位提示。只读目录名与少量特征文件，不写入、不执行任何东西。
/// </summary>
public static class GameInstallScanner
{
    private static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "WinSxS", "System32", "SysWOW64", "$Recycle.Bin", "System Volume Information",
        "node_modules", ".git", ".svn", "ProgramData", "Recovery", "PerfLogs", "Config.Msi",
        "MSOCache", "Isolated", "HMOL-Isolated", "WindowsApps"
    };

    /// <summary>
    /// 扫描本机固定磁盘（默认最多 4 层、5000 个目录）。发现候选目录后不再继续深入它的子目录，
    /// 避免同一个游戏下的 Maps / Saved Games 等子目录被反复报出来。
    /// </summary>
    public static IReadOnlyList<GameInstallCandidate> Scan(int maxDepth = 4, int maxDirectories = 4000,
        CancellationToken token = default)
    {
        var results = new List<GameInstallCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 每个固定磁盘各用一个队列轮流取一个目录：避免某块盘（例如系统盘）目录特别多时
        // 把扫描名额全部占完，导致别的盘上的游戏还没轮到就被跳过。
        var queues = new List<Queue<(string Directory, int Depth)>>();

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;

                var queue = new Queue<(string Directory, int Depth)>();
                queue.Enqueue((drive.RootDirectory.FullName, 0));
                queues.Add(queue);
            }
        }
        catch
        {
            // 枚举磁盘失败就当作没有候选
        }

        var visited = 0;

        while (queues.Count > 0 && visited < maxDirectories)
        {
            if (token.IsCancellationRequested) break;

            for (var i = queues.Count - 1; i >= 0; i--)
            {
                if (visited >= maxDirectories || token.IsCancellationRequested) break;

                var queue = queues[i];
                if (queue.Count == 0)
                {
                    queues.RemoveAt(i);
                    continue;
                }

                var (directory, depth) = queue.Dequeue();
                visited++;

                if (IsOwnDirectory(directory)) continue;

                var kind = DetectKindDirect(directory);

                if (kind is not null)
                {
                    var normalized = GameLocator.NormalizePath(directory);
                    if (seen.Add(normalized)) results.Add(new GameInstallCandidate(kind.Value, normalized));
                    continue;
                }

                if (depth >= maxDepth) continue;

                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(directory))
                    {
                        if (token.IsCancellationRequested) break;

                        var name = Path.GetFileName(sub);
                        if (SkipNames.Contains(name)) continue;
                        if (IsOwnDirectory(sub)) continue;

                        try
                        {
                            var attributes = File.GetAttributes(sub);
                            if ((attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                                continue;
                        }
                        catch
                        {
                            continue;
                        }

                        queue.Enqueue((sub, depth + 1));
                    }
                }
                catch
                {
                    // 个别目录无权访问时跳过，不影响扫描
                }
            }
        }

        return results
            .OrderBy(item => item.Kind)
            .ThenBy(item => item.Directory, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>直接按目录里的特征文件判断类型（不像 <see cref="GameLocator.DetectKind"/> 那样看父目录）。</summary>
    public static GameKind? DetectKindDirect(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }

        if (Directory.Exists(Path.Combine(full, GameLocator.MentalOmegaFolderName)) ||
            File.Exists(Path.Combine(full, "MentalOmegaClient.exe")) ||
            File.Exists(Path.Combine(full, "Mental Omega.exe")))
            return GameKind.MentalOmega;

        if (File.Exists(Path.Combine(full, "gamemd.exe")) ||
            File.Exists(Path.Combine(full, "ra2md.exe")) ||
            File.Exists(Path.Combine(full, "yuri.exe")) ||
            (File.Exists(Path.Combine(full, "ra2md.mix")) && File.Exists(Path.Combine(full, "ra2md.csf"))))
            return GameKind.YurisRevenge;

        if (File.Exists(Path.Combine(full, "ra2.exe"))) return GameKind.OriginalRa2;

        if (File.Exists(Path.Combine(full, "game.exe")) &&
            (File.Exists(Path.Combine(full, "ra2.mix")) || File.Exists(Path.Combine(full, "language.mix"))))
            return GameKind.OriginalRa2;

        return null;
    }

    /// <summary>跳过启动器自身目录与数据目录（隔离目录里也有一份游戏文件，不应被当成新安装）。</summary>
    private static bool IsOwnDirectory(string path)
    {
        return IsUnder(path, Paths.Data) || IsUnder(path, Paths.ExecutableDirectory);

        static bool IsUnder(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return false;

            try
            {
                var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var baseDir = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                return string.Equals(full, baseDir, StringComparison.OrdinalIgnoreCase) ||
                       full.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
}
