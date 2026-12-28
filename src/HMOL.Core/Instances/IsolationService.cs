using System.IO;
using System.Runtime.InteropServices;
using HMOL.Core.App;
using HMOL.Core.Games;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using Microsoft.Win32;

namespace HMOL.Core.Instances;

/// <summary>
/// 版本隔离：为实例创建独立的游戏运行目录，所有可变数据（配置、存档、地图、包、日志）都落在隔离目录，
/// 大体积只读资源用硬链接指向原始本体，不复制字节也不改动本体。
///
/// <para>
/// 隔离目录放在 HMOL 数据目录下的 <c>Isolated\&lt;id&gt;\game</c>（与游戏同卷时），
/// 跨卷时退到游戏目录同级的 <c>HMOL-Isolated\&lt;id&gt;\game</c>，保证硬链接可用；原始游戏目录始终只读。
/// </para>
/// </summary>
public static class IsolationService
{
    /// <summary>启动游戏前保存的注册表安装路径（退出后恢复，避免污染本体与其它实例）。</summary>
    public sealed record LaunchRegistrySnapshot(string? InstallPath);

    private const string RegistryKeyPath = @"Software\Westwood\Mental Omega";
    private const string RegistryValueName = "InstallPath";

    /// <summary>复制到隔离目录的可变顶级目录（不参与硬链接）。</summary>
    private static readonly HashSet<string> MutableTopDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Client",
        "debug",
        "Saved Games",
        "Screenshots",
        "对局记录",
        "Maps",
        "INI"
    };

    /// <summary>体积大且游戏运行时只读的媒体/数据扩展名：在隔离目录里用硬链接共享。</summary>
    private static readonly HashSet<string> SharedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mix",
        ".btm",
        ".pbt",
        ".png",
        ".xnb",
        ".wma",
        ".bik",
        ".wav",
        ".wsa",
        ".aud",
        ".shp",
        ".vxl",
        ".hva",
        ".csf",
        ".pcx",
        ".fnt"
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>
    /// 确保隔离目录已创建。未开启隔离直接返回 true；开启时若目录不存在则从本体做硬链接克隆。
    /// </summary>
    public static bool EnsureProfile(GameInstance instance, out string? error)
    {
        error = null;

        if (instance is null || !instance.IsolationEnabled) return true;

        var baseDir = GameLocator.NormalizePath(instance.GameDir);
        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
        {
            error = Loc.F("游戏本体目录不存在：{0}", instance.GameDir);
            return false;
        }

        if (string.IsNullOrWhiteSpace(instance.IsolatedGameDir))
        {
            instance.IsolatedGameDir = BuildDefaultProfileDir(instance, baseDir);
            Log.Info(Loc.F("已为实例「{0}」分配隔离目录：{1}", instance.Name, instance.IsolatedGameDir));
        }

        var profileDir = GameLocator.NormalizePath(instance.IsolatedGameDir);

        if (PathGuard.IsInside(baseDir, profileDir) || GameLocator.IsSamePath(baseDir, profileDir))
        {
            error = Loc.T("隔离目录不能位于游戏本体目录内。");
            return false;
        }

        // 目录已经存在就认为之前已建好（创建过程走临时目录 + 改名，半成品不会出现在正式路径上）
        if (Directory.Exists(profileDir)) return true;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var parent = Path.GetDirectoryName(profileDir);

        if (string.IsNullOrWhiteSpace(parent))
        {
            error = Loc.T("无法确定隔离目录的上级目录。");
            return false;
        }

        var temp = profileDir + ".creating-" + Guid.NewGuid().ToString("N");

        try
        {
            Directory.CreateDirectory(parent);
            Directory.CreateDirectory(temp);

            var hardlinked = 0;
            var copied = 0;
            var failed = 0;

            // 文件之间互不依赖：并行建立硬链接/复制，把几千个文件的元数据操作时间压下来
            var sources = Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories).ToList();

            Parallel.ForEach(sources,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
                source =>
                {
                    var relative = Path.GetRelativePath(baseDir, source);
                    var destination = Path.Combine(temp, relative);

                    try
                    {
                        var directory = Path.GetDirectoryName(destination);
                        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                        if (ShouldHardLink(relative) && CreateHardLinkW(destination, source, IntPtr.Zero))
                        {
                            Interlocked.Increment(ref hardlinked);
                        }
                        else
                        {
                            File.Copy(source, destination, overwrite: false);
                            Interlocked.Increment(ref copied);
                        }
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        Log.Warn(Loc.F("隔离目录复制文件失败：{0}（{1}）", relative, ex.Message));
                    }
                });

            Directory.Move(temp, profileDir);
            watch.Stop();

            Log.Info(Loc.F("隔离目录创建完成：{0}（硬链接 {1} 个，复制 {2} 个，失败 {3} 个，耗时 {4} ms）",
                profileDir, hardlinked, copied, failed, watch.ElapsedMilliseconds));

            if (failed > 0)
            {
                Log.Warn(Loc.F("隔离目录有 {0} 个文件未能复制/链接，可能影响该版本启动。", failed));
            }

            return true;
        }
        catch (Exception ex)
        {
            try
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            }
            catch
            {
                // 清理临时目录失败不覆盖原始错误
            }

            error = ex.Message;
            Log.Error(Loc.F("创建隔离目录失败：{0}", profileDir), ex);
            return false;
        }
    }

    /// <summary>
    /// 隔离目录体检修复：把隔离目录里相对本体缺失的只读文件补齐（只补不删，原始游戏目录保持只读）。
    /// 存档 / 配置 / 地图等可变目录不参与比对，避免把用户在隔离目录里删掉的东西又还原回来；
    /// 隔离目录整个不存在时退回 <see cref="EnsureProfile"/> 重新创建。
    /// </summary>
    public static (bool Ok, int Synced, int Failed, string Message) SyncMissingFiles(GameInstance instance)
    {
        if (instance is null || !instance.IsolationEnabled)
            return (false, 0, 0, Loc.T("只有开启版本隔离的实例才能补齐隔离目录。"));

        var baseDir = GameLocator.NormalizePath(instance.GameDir);
        if (!Directory.Exists(baseDir))
            return (false, 0, 0, Loc.F("游戏本体目录不存在：{0}", instance.GameDir));

        var profileDir = string.IsNullOrWhiteSpace(instance.IsolatedGameDir)
            ? string.Empty
            : GameLocator.NormalizePath(instance.IsolatedGameDir);

        if (profileDir.Length == 0 || !Directory.Exists(profileDir))
        {
            if (!EnsureProfile(instance, out var error))
                return (false, 0, 0, Loc.F("创建隔离目录失败：{0}", error));

            return (true, 0, 0, Loc.T("已重新创建隔离目录，并同步了本体文件。"));
        }

        var synced = 0;
        var failed = 0;

        try
        {
            foreach (var source in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(baseDir, source);
                if (IsMutablePath(relative)) continue;

                var destination = Path.Combine(profileDir, relative);
                if (File.Exists(destination)) continue;

                try
                {
                    var directory = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    if (ShouldHardLink(relative) && CreateHardLinkW(destination, source, IntPtr.Zero))
                    {
                        synced++;
                    }
                    else
                    {
                        File.Copy(source, destination, overwrite: false);
                        synced++;
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn(Loc.F("补齐隔离目录文件失败：{0}（{1}）", relative, ex.Message));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("补齐隔离目录失败：{0}", profileDir), ex);
            return (false, synced, failed, Loc.F("扫描游戏本体目录失败：{0}", ex.Message));
        }

        if (synced == 0 && failed == 0)
            return (true, 0, 0, Loc.T("隔离目录文件完整，无需补齐。"));

        Log.Info(Loc.F("隔离目录补齐完成：补入 {0} 个文件，失败 {1} 个 → {2}", synced, failed, profileDir));
        return failed == 0
            ? (true, synced, failed, Loc.F("已补齐隔离目录缺失的 {0} 个文件。", synced))
            : (true, synced, failed, Loc.F("已补齐 {0} 个文件，另有 {1} 个失败（可能被占用或无权访问）。", synced, failed));
    }

    /// <summary>相对路径是否落在可变的顶级目录里（这些目录不参与「缺失补齐」比对）。</summary>
    private static bool IsMutablePath(string relativePath)
    {
        var normalized = relativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var separator = normalized.IndexOf(Path.DirectorySeparatorChar);
        var top = separator >= 0 ? normalized[..separator] : string.Empty;
        return MutableTopDirectories.Contains(top);
    }

    /// <summary>删除实例时顺带清理它的隔离目录；只清理 HMOL 自己建在隔离根下的目录。</summary>
    public static void DeleteProfile(GameInstance instance)
    {
        if (instance is null || string.IsNullOrWhiteSpace(instance.IsolatedGameDir)) return;

        try
        {
            var profileDir = GameLocator.NormalizePath(instance.IsolatedGameDir);
            var owner = Path.GetDirectoryName(profileDir);
            if (string.IsNullOrWhiteSpace(owner)) return;

            var ownerName = Path.GetFileName(owner);
            var rootName = Path.GetFileName(Path.GetDirectoryName(owner) ?? string.Empty);

            if (!string.Equals(ownerName, instance.Id, StringComparison.OrdinalIgnoreCase) ||
                (!string.Equals(rootName, "Isolated", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(rootName, "HMOL-Isolated", StringComparison.OrdinalIgnoreCase)))
            {
                Log.Warn(Loc.F("隔离目录路径不符合预期，跳过删除：{0}", profileDir));
                return;
            }

            if (Directory.Exists(owner))
            {
                Directory.Delete(owner, recursive: true);
                Log.Info(Loc.F("已删除隔离目录：{0}", owner));
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("删除隔离目录失败：{0}", ex.Message));
        }
    }

    /// <summary>启动前把 MO 的注册表安装路径切到本次实际目录，避免客户端把全局值写到别处。</summary>
    public static LaunchRegistrySnapshot? ApplyLaunchRegistry(string gameDir)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, writable: true);
            if (key is null) return null;

            var previous = key.GetValue(RegistryValueName) as string;
            var value = gameDir.Replace('\\', '/').TrimEnd('/') + "/";
            key.SetValue(RegistryValueName, value, RegistryValueKind.String);
            return new LaunchRegistrySnapshot(previous);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("切换 MO 注册表安装路径失败：{0}", ex.Message));
            return null;
        }
    }

    /// <summary>游戏退出后还原启动前的注册表安装路径。</summary>
    public static void RestoreLaunchRegistry(LaunchRegistrySnapshot? snapshot)
    {
        if (snapshot is null) return;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, writable: true);
            if (key is null) return;

            if (snapshot.InstallPath is null)
                key.DeleteValue(RegistryValueName, throwOnMissingValue: false);
            else
                key.SetValue(RegistryValueName, snapshot.InstallPath, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("恢复 MO 注册表安装路径失败：{0}", ex.Message));
        }
    }

    private static string BuildDefaultProfileDir(GameInstance instance, string baseDir)
    {
        string root;

        if (PathGuard.SameVolume(Paths.Data, baseDir))
        {
            root = Path.Combine(Paths.Data, "Isolated");
        }
        else
        {
            var parent = Path.GetDirectoryName(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent))
                parent = Path.GetPathRoot(baseDir) ?? Paths.Data;

            root = Path.Combine(parent, "HMOL-Isolated");
        }

        return Path.Combine(root, instance.Id, "game");
    }

    /// <summary>相对路径是否属于可硬链接共享的只读大文件。</summary>
    private static bool ShouldHardLink(string relativePath)
    {
        var normalized = relativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var separator = normalized.IndexOf(Path.DirectorySeparatorChar);
        var top = separator >= 0 ? normalized[..separator] : string.Empty;

        if (MutableTopDirectories.Contains(top)) return false;

        // 官方地图目录（MapsMO）全是只读大资源；用户地图在 Maps\Custom（走复制）
        if (string.Equals(top, "MapsMO", StringComparison.OrdinalIgnoreCase)) return true;

        var extension = Path.GetExtension(normalized);
        return extension.Length > 0 && SharedExtensions.Contains(extension);
    }
}
