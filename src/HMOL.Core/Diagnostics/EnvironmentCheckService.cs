using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using HMOL.Core.App;
using HMOL.Core.Backup;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Packages;

namespace HMOL.Core.Diagnostics;

public enum EnvCheckLevel
{
    Pass,
    Info,
    Warn,
    Fail
}

public sealed record EnvCheckItem(string Title, string Detail, EnvCheckLevel Level);

/// <summary>
/// 启动器环境自检：检查系统版本、运行权限、数据目录可写性、包目录、当前实例与磁盘空间，
/// 结果只读，不修改任何配置或文件，用于快速判断"为什么启动器或游戏不对劲"。
/// </summary>
public static class EnvironmentCheckService
{
    public static IReadOnlyList<EnvCheckItem> Run()
    {
        var items = new List<EnvCheckItem>();

        CheckOperatingSystem(items);
        items.Add(new EnvCheckItem(Loc.T("运行权限"),
            IsAdministrator()
                ? Loc.T("当前以管理员身份运行。")
                : Loc.T("当前以普通权限运行；启动需要管理员的游戏时会单独请求提权。"),
            EnvCheckLevel.Info));

        CheckDataDirectory(items);
        CheckPackageDirectories(items);
        CheckCurrentInstance(items);
        CheckDisks(items);
        CheckLogsAndCache(items);

        return items;
    }

    private static void CheckOperatingSystem(List<EnvCheckItem> items)
    {
        try
        {
            var version = Environment.OSVersion.Version;
            var supported = version.Major >= 10 && version.Build >= 17763;
            var arch = RuntimeInformation.OSArchitecture.ToString();

            items.Add(new EnvCheckItem(
                Loc.T("操作系统"),
                Loc.F("{0}（{1}）· {2}", Environment.OSVersion.VersionString, arch,
                    supported ? Loc.T("满足 Windows 10 1809 及以上要求。") : Loc.T("系统版本较旧，可能影响界面渲染与稳定性。")),
                supported ? EnvCheckLevel.Pass : EnvCheckLevel.Warn));
        }
        catch (Exception ex)
        {
            items.Add(new EnvCheckItem(Loc.T("操作系统"), Loc.F("读取系统信息失败：{0}", ex.Message), EnvCheckLevel.Warn));
        }
    }

    private static void CheckDataDirectory(List<EnvCheckItem> items)
    {
        try
        {
            Directory.CreateDirectory(Paths.Data);
            var probe = Path.Combine(Paths.Data, ".envcheck-" + Guid.NewGuid().ToString("N"));

            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);

            items.Add(new EnvCheckItem(Loc.T("数据目录"),
                Loc.F("读写正常：{0}", Paths.Data), EnvCheckLevel.Pass));
        }
        catch (Exception ex)
        {
            items.Add(new EnvCheckItem(Loc.T("数据目录"),
                Loc.F("无法写入数据目录：{0}（{1}）", Paths.Data, ex.Message), EnvCheckLevel.Fail));
        }
    }

    private static void CheckPackageDirectories(List<EnvCheckItem> items)
    {
        try
        {
            var missing = PackageTypes.All
                .Where(type => !Directory.Exists(PackageTypes.DirectoryOf(type)))
                .Select(type => Loc.T(PackageTypes.Of(type).DisplayName))
                .ToList();

            items.Add(missing.Count == 0
                ? new EnvCheckItem(Loc.T("包目录"), Loc.F("四类包目录均存在：{0}", Paths.Packages), EnvCheckLevel.Pass)
                : new EnvCheckItem(Loc.T("包目录"), Loc.F("以下包目录不存在（进入包管理时会自动创建）：{0}", string.Join(Loc.T("、"), missing)), EnvCheckLevel.Warn));
        }
        catch (Exception ex)
        {
            items.Add(new EnvCheckItem(Loc.T("包目录"), Loc.F("检查包目录失败：{0}", ex.Message), EnvCheckLevel.Warn));
        }
    }

    private static void CheckCurrentInstance(List<EnvCheckItem> items)
    {
        var instance = InstanceManager.Current;

        if (instance is null)
        {
            items.Add(new EnvCheckItem(Loc.T("当前实例"), Loc.T("还没有设置当前实例。"), EnvCheckLevel.Info));
            return;
        }

        if (!Directory.Exists(instance.EffectiveGameDir))
        {
            items.Add(new EnvCheckItem(Loc.T("当前实例"),
                Loc.F("当前实例「{0}」的游戏目录不可用：{1}", instance.Name, instance.EffectiveGameDir),
                EnvCheckLevel.Warn));
            return;
        }

        items.Add(new EnvCheckItem(Loc.T("当前实例"),
            Loc.F("当前实例「{0}」目录可用{1}", instance.Name,
                instance.IsolationEnabled ? Loc.T("（版本隔离已开启）") : string.Empty),
            EnvCheckLevel.Pass));
    }

    private static void CheckDisks(List<EnvCheckItem> items)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(Paths.Data));
            if (string.IsNullOrWhiteSpace(root)) return;

            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;

            const long minFree = 500L * 1024 * 1024;
            var free = drive.AvailableFreeSpace;

            items.Add(new EnvCheckItem(Loc.T("磁盘空间"),
                free < minFree
                    ? Loc.F("数据目录所在磁盘仅剩 {0}，建议清理空间。", BackupService.FormatSize(free))
                    : Loc.F("数据目录所在磁盘剩余 {0}。", BackupService.FormatSize(free)),
                free < minFree ? EnvCheckLevel.Warn : EnvCheckLevel.Pass));
        }
        catch (Exception ex)
        {
            items.Add(new EnvCheckItem(Loc.T("磁盘空间"), Loc.F("读取磁盘信息失败：{0}", ex.Message), EnvCheckLevel.Warn));
        }
    }

    private static void CheckLogsAndCache(List<EnvCheckItem> items)
    {
        try
        {
            var logBytes = Directory.Exists(Paths.Log) ? DirectoryCopier.GetSize(Paths.Log) : 0;
            var cacheBytes = Directory.Exists(Paths.Cache) ? DirectoryCopier.GetSize(Paths.Cache) : 0;

            items.Add(new EnvCheckItem(Loc.T("日志与缓存"),
                Loc.F("日志目录 {0} · 缓存目录 {1}。可在「清理工具」里一键清理。",
                    BackupService.FormatSize(logBytes), BackupService.FormatSize(cacheBytes)),
                EnvCheckLevel.Info));
        }
        catch (Exception ex)
        {
            items.Add(new EnvCheckItem(Loc.T("日志与缓存"), Loc.F("统计日志与缓存失败：{0}", ex.Message), EnvCheckLevel.Info));
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
