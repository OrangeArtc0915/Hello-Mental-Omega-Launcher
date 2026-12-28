using System.IO;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.Localization;
using HMOL.Core.Packages;

namespace HMOL.Core.Launch;

/// <summary>启动前检查里的一条结果。Blocking 表示目录 / 主程序缺失这类硬错误，继续启动也必然失败。</summary>
public sealed record LaunchCheckItem(string Title, string Detail, bool Blocking);

public sealed class LaunchCheckResult
{
    public IReadOnlyList<LaunchCheckItem> Items { get; init; } = [];

    public bool HasBlocking => Items.Any(item => item.Blocking);

    public bool HasWarnings => Items.Any(item => !item.Blocking);

    public bool HasIssues => Items.Count > 0;
}

/// <summary>
/// 启动前轻量检查：目录、主程序、隔离目录、已启用包源文件、包冲突、磁盘空间。
/// 只读检查，不修改任何文件；全部正常时不打扰用户直接启动，有警告时交给界面让用户决定是否继续。
/// </summary>
public static class LaunchPreCheckService
{
    private const long MinimumFreeBytes = 200L * 1024 * 1024;

    public static LaunchCheckResult Check(GameInstance instance, string? executableOverride = null)
    {
        var items = new List<LaunchCheckItem>();

        if (instance is null)
        {
            items.Add(new LaunchCheckItem(Loc.T("实例无效"), Loc.T("没有指定要启动的实例。"), true));
            return new LaunchCheckResult { Items = items };
        }

        var gameDir = instance.EffectiveGameDir;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            items.Add(new LaunchCheckItem(Loc.T("游戏目录不存在"),
                Loc.F("实际运行目录不存在，请检查实例设置或游戏是否被移动：\n{0}", gameDir), true));
            return new LaunchCheckResult { Items = items };
        }

        string? executable;
        try
        {
            executable = string.IsNullOrWhiteSpace(executableOverride)
                ? GameLocator.FindExecutable(gameDir, instance.Kind)
                : GameLocator.ResolveExecutable(gameDir, executableOverride);
        }
        catch
        {
            executable = null;
        }

        if (executable is null)
        {
            items.Add(new LaunchCheckItem(Loc.T("找不到游戏主程序"),
                string.IsNullOrWhiteSpace(executableOverride)
                    ? Loc.F("在目录里没有找到该游戏类型的默认主程序：\n{0}", gameDir)
                    : Loc.F("指定的主程序不存在：\n{0}", executableOverride), true));
        }

        if (instance.IsolationEnabled && !Directory.Exists(instance.IsolatedGameDir))
        {
            items.Add(new LaunchCheckItem(Loc.T("隔离目录尚未创建"),
                Loc.T("本次启动时会自动创建隔离目录，第一次可能需要稍等片刻。"), false));
        }

        if (instance.IsolationEnabled)
        {
            try
            {
                var layers = PackageLayerService.List(instance);
                var enabled = layers.Where(layer => layer.Enabled).ToList();

                var missingSources = new List<string>();
                foreach (var layer in enabled)
                {
                    var type = PackageTypes.ParseOrNull(layer.PackageType);
                    if (type is null) continue;

                    var entry = PackageLibrary.FindByRecordName(type.Value, layer.SourceName)
                                ?? PackageLibrary.FindByRecordName(type.Value, layer.PackageName);
                    if (entry is null) missingSources.Add(layer.PackageName);
                }

                if (missingSources.Count > 0)
                {
                    items.Add(new LaunchCheckItem(Loc.T("已启用包的源文件缺失"),
                        Loc.F("以下包当前已生效，但包库里的源文件找不到了，后续无法再次启用：\n{0}",
                            string.Join("、", missingSources.Take(8))), false));
                }

                var conflicts = PackageLayerService.FindConflicts(instance);
                if (conflicts.Count > 0)
                {
                    var sample = conflicts.Take(5).Select(conflict =>
                        Loc.F("  · {0}（当前生效：{1}）", conflict.Path, conflict.Winner.PackageName));
                    var more = conflicts.Count > 5 ? Loc.F("\n  … 另外 {0} 个文件", conflicts.Count - 5) : string.Empty;

                    items.Add(new LaunchCheckItem(Loc.T("存在包文件冲突"),
                        Loc.F("有 {0} 个文件被多个已启用包同时修改：\n{1}{2}",
                            conflicts.Count, string.Join("\n", sample), more), false));
                }
            }
            catch (Exception ex)
            {
                items.Add(new LaunchCheckItem(Loc.T("读取包层信息失败"),
                    Loc.F("启动仍可继续，但包状态可能不完整：{0}", ex.Message), false));
            }
        }

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(gameDir));
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.AvailableFreeSpace < MinimumFreeBytes)
                {
                    items.Add(new LaunchCheckItem(Loc.T("磁盘剩余空间不足"),
                        Loc.F("游戏所在磁盘仅剩 {0}，建议先清理一些空间再启动。",
                            Backup.BackupService.FormatSize(drive.AvailableFreeSpace)), false));
                }
            }
        }
        catch
        {
            // 磁盘信息取不到时不打扰启动
        }

        return new LaunchCheckResult { Items = items };
    }
}
