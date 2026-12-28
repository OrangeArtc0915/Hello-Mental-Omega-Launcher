using System.IO;
using System.Text;
using HMOL.Core.App;
using HMOL.Core.Backup;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using HMOL.Core.Packages;

namespace HMOL.Core.Diagnostics;

/// <summary>体检结果的等级。</summary>
public enum HealthLevel
{
    Pass,
    Info,
    Warn,
    Fail
}

/// <summary>体检项可执行的修复动作。全部只动启动器侧；修改游戏 ini 会先备份原文件。</summary>
public enum HealthFixKind
{
    None,
    ResetKind,
    ResetExecutable,
    SyncIsolation,
    ReapplyLayers,
    FixGameIni,
    RelocateDirectory
}

/// <summary>体检里的一项结果。</summary>
public sealed record GameHealthItem(
    string Title,
    string Detail,
    HealthLevel Level,
    HealthFixKind Fix = HealthFixKind.None,
    string FixLabel = "",
    int FixWidth = 0,
    int FixHeight = 0);

/// <summary>某个实例的体检报告。</summary>
public sealed class GameHealthReport
{
    public required GameInstance Instance { get; init; }

    public string KindName { get; init; } = string.Empty;

    /// <summary>识别到的版本号；识别不到为空串。</summary>
    public string VersionText { get; init; } = string.Empty;

    public IReadOnlyList<GameHealthItem> Items { get; init; } = [];

    public int PassCount => Items.Count(item => item.Level == HealthLevel.Pass);

    public int WarnCount => Items.Count(item => item.Level == HealthLevel.Warn);

    public int FailCount => Items.Count(item => item.Level == HealthLevel.Fail);

    public bool HasIssues => WarnCount + FailCount > 0;

    public bool HasFixable => Items.Any(item => item.Fix != HealthFixKind.None);

    /// <summary>导出成纯文本报告（复制到剪贴板 / 存成 txt 用）。</summary>
    public string ToText()
    {
        var builder = new StringBuilder();

        builder.AppendLine(Loc.T("HMOL 游戏体检报告"));
        builder.AppendLine(Loc.F("实例：{0}", Instance.Name));
        builder.AppendLine(Loc.F("类型：{0}{1}", KindName,
            VersionText.Length > 0 ? Loc.F("（{0}）", VersionText) : string.Empty));
        builder.AppendLine(Loc.F("目录：{0}", Instance.GameDir));
        builder.AppendLine(Loc.F("体检时间：{0:yyyy-MM-dd HH:mm:ss}", DateTime.Now));
        builder.AppendLine(Loc.F("结果：通过 {0} 项，提醒 {1} 项，异常 {2} 项", PassCount, WarnCount, FailCount));
        builder.AppendLine(new string('-', 40));

        foreach (var item in Items)
        {
            builder.AppendLine(Loc.F("[{0}] {1}", LevelName(item.Level), item.Title));
            builder.AppendLine("    " + item.Detail.Replace("\n", "\n    "));
        }

        return builder.ToString();
    }

    private static string LevelName(HealthLevel level) => level switch
    {
        HealthLevel.Pass => Loc.T("通过"),
        HealthLevel.Warn => Loc.T("提醒"),
        HealthLevel.Fail => Loc.T("异常"),
        _ => Loc.T("信息")
    };
}

/// <summary>
/// 游戏体检与修复：按游戏类型分别检查主程序与版本、核心文件完整性、游戏配置与分辨率、
/// 存档与崩溃线索、渲染补丁、版本隔离目录与包层状态。
///
/// <para>
/// 文件清单按已核实的各游戏安装结构整理：
/// 原版红警2（game.exe / ra2.exe + ra2.mix / language.mix / maps01.mix / maps02.mix 等）、
/// 尤里的复仇（gamemd.exe / ra2md.exe + ra2md.mix / langmd.mix / expandmd01.mix / ra2md.csf 等）、
/// 心灵终结（MentalOmegaClient.exe / gamemd.exe / Syringe.exe / Ares.dll / Phobos.dll 等）。
/// </para>
///
/// <para>
/// 检查本身只读；修复只动启动器配置与隔离目录，修改游戏 ini 前会把原文件备份成 .bak-时间戳。
/// </para>
/// </summary>
public static class GameHealthService
{
    /// <summary>尤里的复仇 1.001 版 gamemd.exe 的 PE 时间戳（Ares 与心灵终结都以 1.001 为基准）。</summary>
    public const uint Yr1001Timestamp = 0x3BDF544E;

    private const int MinScreenWidth = 640;
    private const int MinScreenHeight = 480;
    private const int MaxScreenWidth = 8192;
    private const int MaxScreenHeight = 4320;

    private const long MinimumFreeBytes = 500L * 1024 * 1024;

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

    public static GameHealthReport Check(GameInstance instance, int preferredWidth = 1280, int preferredHeight = 720)
    {
        var items = new List<GameHealthItem>();
        var kindName = GameKinds.DisplayName(instance.Kind);
        var baseDir = instance.GameDir;
        var versionText = string.Empty;

        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
        {
            items.Add(new GameHealthItem(Loc.T("游戏目录"),
                Loc.F("游戏目录不存在或已被移动：{0}", baseDir), HealthLevel.Fail,
                HealthFixKind.RelocateDirectory, Loc.T("重新定位目录…")));
            return new GameHealthReport
            {
                Instance = instance,
                KindName = kindName,
                Items = items
            };
        }

        CheckKind(instance, baseDir, items);
        CheckExecutable(instance, items);
        versionText = CheckVersion(instance, baseDir, items);
        CheckCoreFiles(instance, baseDir, items);
        CheckGameIni(instance, baseDir, preferredWidth, preferredHeight, items);
        CheckSaves(instance, baseDir, items);
        CheckDebugClues(baseDir, items);
        CheckRenderer(baseDir, items);
        CheckIsolation(instance, baseDir, items);
        CheckDisk(baseDir, items);
        CheckPath(baseDir, items);

        return new GameHealthReport
        {
            Instance = instance,
            KindName = kindName,
            VersionText = versionText,
            Items = items
        };
    }

    /// <summary>
    /// 快速体检（实例卡片上的健康标识用）：只检查目录、主程序、类型匹配、核心文件、分辨率与隔离目录等
    /// 几项高价值项目，不做整目录扫描；完整体检仍走 <see cref="Check"/>。
    /// </summary>
    public static HealthLevel QuickCheck(GameInstance instance)
    {
        if (instance is null) return HealthLevel.Fail;

        var baseDir = instance.GameDir;
        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir)) return HealthLevel.Fail;
        if (instance.ExecutablePath is null) return HealthLevel.Fail;

        var detected = GameLocator.DetectKind(baseDir);
        if (detected is not null && detected.Value != instance.Kind) return HealthLevel.Warn;

        var required = CoreFiles(instance.Kind);
        if (required.Length > 0 && required.Any(name => !File.Exists(Path.Combine(baseDir, name))))
            return HealthLevel.Warn;

        if (instance.Kind == GameKind.OriginalRa2 &&
            !File.Exists(Path.Combine(baseDir, "game.exe")) &&
            !File.Exists(Path.Combine(baseDir, "ra2.exe")))
            return HealthLevel.Warn;

        var ini = FindConfigFile(baseDir, instance.Kind);
        if (ini is not null)
        {
            var (hasSection, width, height, _) = ReadVideoSettings(ini);
            var valid = hasSection &&
                        width is >= MinScreenWidth and <= MaxScreenWidth &&
                        height is >= MinScreenHeight and <= MaxScreenHeight;

            if (!valid) return HealthLevel.Warn;
        }

        if (instance.IsolationEnabled)
        {
            var profileDir = string.IsNullOrWhiteSpace(instance.IsolatedGameDir)
                ? string.Empty
                : GameLocator.NormalizePath(instance.IsolatedGameDir);

            if (profileDir.Length == 0 || !Directory.Exists(profileDir)) return HealthLevel.Warn;

            if (GameLocator.FindExecutable(profileDir, instance.Kind) is null &&
                GameLocator.ResolveExecutable(profileDir, instance.EffectiveExecutable) is null)
                return HealthLevel.Warn;

            try
            {
                foreach (var layer in PackageLayerService.List(instance).Where(layer => layer.Enabled))
                {
                    var type = PackageTypes.ParseOrNull(layer.PackageType);
                    if (type is null) continue;
                    if (PackageLibrary.FindByRecordName(type.Value, layer.SourceName) is not null) continue;
                    if (PackageLibrary.FindByRecordName(type.Value, layer.PackageName) is not null) continue;

                    return HealthLevel.Warn;
                }
            }
            catch
            {
                return HealthLevel.Warn;
            }
        }

        return HealthLevel.Pass;
    }

    private static void CheckKind(GameInstance instance, string baseDir, List<GameHealthItem> items)
    {
        var detected = GameLocator.DetectKind(baseDir);

        if (detected is not null && detected.Value != instance.Kind)
        {
            items.Add(new GameHealthItem(Loc.T("游戏类型"),
                Loc.F("实例当前设为「{0}」，但目录特征更像「{1}」。",
                    GameKinds.DisplayName(instance.Kind), GameKinds.DisplayName(detected.Value)),
                HealthLevel.Warn, HealthFixKind.ResetKind,
                Loc.F("改为「{0}」", GameKinds.DisplayName(detected.Value))));
            return;
        }

        items.Add(new GameHealthItem(Loc.T("游戏类型"),
            detected is null
                ? Loc.F("实例类型：{0}（目录里没有可用于自动识别的特征文件）。", GameKinds.DisplayName(instance.Kind))
                : Loc.F("实例类型：{0}，与目录特征一致。", GameKinds.DisplayName(instance.Kind)),
            HealthLevel.Pass));
    }

    private static void CheckExecutable(GameInstance instance, List<GameHealthItem> items)
    {
        var executable = instance.ExecutablePath;

        if (executable is null)
        {
            var candidates = GameLocator.DefaultExecutables(instance.Kind);
            var detail = candidates.Count > 0
                ? Loc.F("在目录里没有找到该游戏类型的默认主程序（{0}）。", string.Join(" / ", candidates))
                : Loc.T("没有指定游戏主程序；其它红警 Mod 需要在编辑实例时手动指定一个可执行文件。");

            var staleCustom = instance.Versions.Count == 0 && !string.IsNullOrWhiteSpace(instance.Executable);
            items.Add(staleCustom
                ? new GameHealthItem(Loc.T("游戏主程序"), detail + Loc.T("实例里指定的主程序文件已不存在。"),
                    HealthLevel.Fail, HealthFixKind.ResetExecutable, Loc.T("恢复自动探测"))
                : new GameHealthItem(Loc.T("游戏主程序"), detail, HealthLevel.Fail));
            return;
        }

        items.Add(new GameHealthItem(Loc.T("游戏主程序"),
            instance.HasMultipleVersions
                ? Loc.F("多版本实例，共 {0} 个版本；当前解析到：{1}", instance.Versions.Count, Path.GetFileName(executable))
                : Loc.F("找到主程序：{0}", Path.GetFileName(executable)),
            HealthLevel.Pass));
    }

    /// <summary>版本识别：心灵终结读 version 文件；尤里的复仇 / 心灵终结校验 gamemd.exe 是否为 1.001。</summary>
    private static string CheckVersion(GameInstance instance, string baseDir, List<GameHealthItem> items)
    {
        if (instance.Kind == GameKind.MentalOmega)
        {
            var version = ReadMoVersion(baseDir);

            if (version.Length > 0)
                items.Add(new GameHealthItem(Loc.T("游戏版本"),
                    Loc.F("检测到心灵终结 {0}。", version), HealthLevel.Pass));
            else
                items.Add(new GameHealthItem(Loc.T("游戏版本"),
                    Loc.T("未找到 version 文件，无法读取心灵终结版本号（游戏本体可能不完整）。"), HealthLevel.Info));

            CheckYrEngineTimestamp(baseDir, items, moContext: true);
            return version;
        }

        if (instance.Kind == GameKind.YurisRevenge)
        {
            var confirmed = CheckYrEngineTimestamp(baseDir, items, moContext: false);
            return confirmed ? "1.001" : string.Empty;
        }

        if (instance.Kind == GameKind.OriginalRa2)
        {
            var found = new List<string>();
            if (File.Exists(Path.Combine(baseDir, "game.exe"))) found.Add("game.exe");
            if (File.Exists(Path.Combine(baseDir, "ra2.exe"))) found.Add("ra2.exe");

            if (found.Count > 0)
            {
                items.Add(new GameHealthItem(Loc.T("游戏版本"),
                    Loc.F("检测到原版红警2主程序：{0}。", string.Join("、", found)), HealthLevel.Pass));
            }
        }

        return string.Empty;
    }

    /// <summary>校验 gamemd.exe 的 PE 时间戳是否为尤里的复仇 1.001；返回是否确认是 1.001。</summary>
    private static bool CheckYrEngineTimestamp(string baseDir, List<GameHealthItem> items, bool moContext)
    {
        var gameMd = Path.Combine(baseDir, "gamemd.exe");
        if (!File.Exists(gameMd)) return false;

        var timestamp = ReadPeTimestamp(gameMd);

        if (timestamp == Yr1001Timestamp)
        {
            items.Add(new GameHealthItem(Loc.T("主程序版本"),
                moContext
                    ? Loc.T("gamemd.exe 为尤里的复仇 1.001 原版主程序（Ares 与心灵终结要求）。")
                    : Loc.T("gamemd.exe 为尤里的复仇 1.001 版主程序。"),
                HealthLevel.Pass));
            return true;
        }

        if (timestamp == 0)
        {
            items.Add(new GameHealthItem(Loc.T("主程序版本"),
                Loc.T("无法读取 gamemd.exe 的版本信息。"), HealthLevel.Info));
            return false;
        }

        items.Add(new GameHealthItem(Loc.T("主程序版本"),
            Loc.F("gamemd.exe 的 PE 时间戳为 0x{0:X8}，不是已知的尤里的复仇 1.001（0x{1:X8}）；Ares 与依赖它的内容可能无法正常工作。",
                timestamp, Yr1001Timestamp),
            HealthLevel.Warn));
        return false;
    }

    private static string ReadMoVersion(string baseDir)
    {
        try
        {
            var file = Path.Combine(baseDir, "version");
            if (!File.Exists(file)) return string.Empty;

            foreach (var raw in File.ReadAllLines(file))
            {
                var line = raw.Trim();
                if (!line.StartsWith("Version=", StringComparison.OrdinalIgnoreCase)) continue;

                return line["Version=".Length..].Trim();
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("读取心灵终结 version 文件失败：{0}", ex.Message));
        }

        return string.Empty;
    }

    private static void CheckCoreFiles(GameInstance instance, string baseDir, List<GameHealthItem> items)
    {
        var required = CoreFiles(instance.Kind);

        if (required.Length == 0)
        {
            items.Add(new GameHealthItem(Loc.T("核心文件完整性"),
                Loc.T("其它红警 Mod 没有固定的核心文件清单，跳过这项检查。"), HealthLevel.Info));
            return;
        }

        var missing = required.Where(name => !File.Exists(Path.Combine(baseDir, name))).ToList();

        if (instance.Kind == GameKind.OriginalRa2 &&
            !File.Exists(Path.Combine(baseDir, "game.exe")) &&
            !File.Exists(Path.Combine(baseDir, "ra2.exe")))
        {
            missing.Insert(0, "game.exe / ra2.exe");
        }

        if (missing.Count == 0)
        {
            items.Add(new GameHealthItem(Loc.T("核心文件完整性"),
                Loc.F("已找到全部 {0} 项核心文件。", required.Length), HealthLevel.Pass));
            return;
        }

        items.Add(new GameHealthItem(Loc.T("核心文件完整性"),
            Loc.F("缺少以下核心文件：{0}。\n请检查游戏是否安装完整，或重新安装 / 修复游戏本机文件。",
                string.Join("、", missing)),
            HealthLevel.Warn));
    }

    private static string[] CoreFiles(GameKind kind) => kind switch
    {
        GameKind.MentalOmega =>
        [
            "gamemd.exe", "Syringe.exe", "Ares.dll", "Phobos.dll",
            "binkw32.dll", "blowfish.dll",
            "ra2.mix", "ra2md.mix", "language.mix", "langmd.mix"
        ],
        GameKind.YurisRevenge =>
        [
            "gamemd.exe", "binkw32.dll", "blowfish.dll",
            "ra2.mix", "ra2md.mix", "language.mix", "langmd.mix",
            "expandmd01.mix", "ra2md.csf"
        ],
        GameKind.OriginalRa2 =>
        [
            "binkw32.dll", "blowfish.dll",
            "ra2.mix", "language.mix", "maps01.mix", "maps02.mix"
        ],
        _ => []
    };

    private static void CheckGameIni(GameInstance instance, string baseDir, int preferredWidth, int preferredHeight,
        List<GameHealthItem> items)
    {
        var file = FindConfigFile(baseDir, instance.Kind);

        if (file is null)
        {
            items.Add(new GameHealthItem(Loc.T("游戏配置文件"),
                Loc.T("还没有生成游戏配置文件（首次启动游戏后会自动生成，属于正常情况）。"), HealthLevel.Info));
            return;
        }

        var (hasSection, width, height, windowed) = ReadVideoSettings(file);
        var valid = hasSection &&
                    width is >= MinScreenWidth and <= MaxScreenWidth &&
                    height is >= MinScreenHeight and <= MaxScreenHeight;

        if (!valid)
        {
            var fixWidth = Math.Clamp(preferredWidth, MinScreenWidth, MaxScreenWidth);
            var fixHeight = Math.Clamp(preferredHeight, MinScreenHeight, MaxScreenHeight);

            items.Add(new GameHealthItem(Loc.T("游戏分辨率设置"),
                Loc.F("配置文件 {0} 里的分辨率无效或缺失（ScreenWidth={1}，ScreenHeight={2}）。",
                    Path.GetFileName(file),
                    width?.ToString() ?? Loc.T("未设置"),
                    height?.ToString() ?? Loc.T("未设置")),
                HealthLevel.Warn, HealthFixKind.FixGameIni,
                Loc.F("改为 {0}×{1}", fixWidth, fixHeight), fixWidth, fixHeight));
            return;
        }

        items.Add(new GameHealthItem(Loc.T("游戏分辨率设置"),
            Loc.F("{0}：[Video] 分辨率 {1}×{2}{3}。", Path.GetFileName(file), width, height,
                windowed ? Loc.T("（窗口化）") : string.Empty),
            HealthLevel.Pass));
    }

    private static void CheckSaves(GameInstance instance, string baseDir, List<GameHealthItem> items)
    {
        var dir = Directory.Exists(instance.EffectiveGameDir) ? instance.EffectiveGameDir : baseDir;
        var savedGames = CountFiles(Path.Combine(dir, "Saved Games"));
        var records = CountFiles(Path.Combine(dir, "对局记录"));
        var rootSaves = CountTopFiles(dir, "*.sav");

        if (savedGames + records + rootSaves == 0)
        {
            items.Add(new GameHealthItem(Loc.T("存档记录"),
                Loc.T("还没有发现存档（Saved Games / 对局记录 / *.sav）。"), HealthLevel.Info));
            return;
        }

        items.Add(new GameHealthItem(Loc.T("存档记录"),
            Loc.F("Saved Games 目录 {0} 个文件，对局记录目录 {1} 个文件，根目录 .sav 存档 {2} 个。",
                savedGames, records, rootSaves),
            HealthLevel.Pass));
    }

    private static void CheckDebugClues(string baseDir, List<GameHealthItem> items)
    {
        var parts = new List<string>();

        try
        {
            var debugDir = Path.Combine(baseDir, "debug");
            if (Directory.Exists(debugDir))
            {
                var newest = new DirectoryInfo(debugDir).GetFiles("*.log")
                    .OrderByDescending(file => file.LastWriteTime)
                    .FirstOrDefault();

                if (newest is not null)
                {
                    parts.Add(Loc.F("最近调试日志：{0}（{1:yyyy-MM-dd HH:mm}，{2}）",
                        newest.Name, newest.LastWriteTime, BackupService.FormatSize(newest.Length)));
                }
            }

            var dump = new DirectoryInfo(baseDir).GetFiles("*.dmp")
                .OrderByDescending(file => file.LastWriteTime)
                .FirstOrDefault();

            if (dump is not null)
            {
                parts.Add(Loc.F("发现崩溃转储文件：{0}（{1:yyyy-MM-dd HH:mm}，{2}）",
                    dump.Name, dump.LastWriteTime, BackupService.FormatSize(dump.Length)));
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("读取调试线索失败：{0}", ex.Message));
        }

        items.Add(new GameHealthItem(Loc.T("调试与崩溃线索"),
            parts.Count == 0 ? Loc.T("没有发现调试日志或崩溃转储。") : string.Join("\n", parts),
            HealthLevel.Info));
    }

    private static void CheckRenderer(string baseDir, List<GameHealthItem> items)
    {
        var hasDdraw = File.Exists(Path.Combine(baseDir, "ddraw.dll"));
        var hasIni = File.Exists(Path.Combine(baseDir, "ddraw.ini"));

        items.Add(hasDdraw
            ? new GameHealthItem(Loc.T("渲染兼容"),
                hasIni
                    ? Loc.T("检测到 ddraw.dll 与 ddraw.ini（cnc-ddraw 等渲染补丁已安装）。")
                    : Loc.T("检测到 ddraw.dll（cnc-ddraw 等渲染补丁已安装）。"),
                HealthLevel.Info)
            : new GameHealthItem(Loc.T("渲染兼容"),
                Loc.T("未检测到 ddraw.dll；如遇黑屏、花屏或卡顿，可在启动器里安装 cnc-ddraw 渲染补丁。"),
                HealthLevel.Info));
    }

    private static void CheckIsolation(GameInstance instance, string baseDir, List<GameHealthItem> items)
    {
        if (!instance.IsolationEnabled)
        {
            items.Add(new GameHealthItem(Loc.T("版本隔离"),
                Loc.T("未开启版本隔离；存档与配置直接写在游戏目录。"), HealthLevel.Info));
            return;
        }

        var profileDir = string.IsNullOrWhiteSpace(instance.IsolatedGameDir)
            ? string.Empty
            : GameLocator.NormalizePath(instance.IsolatedGameDir);

        if (profileDir.Length == 0 || !Directory.Exists(profileDir))
        {
            items.Add(new GameHealthItem(Loc.T("隔离目录"),
                Loc.F("隔离目录尚未创建或路径失效：{0}", profileDir.Length == 0 ? Loc.T("未分配") : profileDir),
                HealthLevel.Warn, HealthFixKind.SyncIsolation, Loc.T("补齐隔离目录")));
        }
        else
        {
            var missing = 0;
            var sample = new List<string>();

            try
            {
                foreach (var source in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(baseDir, source);
                    if (IsMutablePath(relative)) continue;

                    if (File.Exists(Path.Combine(profileDir, relative))) continue;

                    missing++;
                    if (sample.Count < 5) sample.Add(relative);
                }
            }
            catch (Exception ex)
            {
                items.Add(new GameHealthItem(Loc.T("隔离目录"),
                    Loc.F("扫描隔离目录失败：{0}", ex.Message), HealthLevel.Warn));
            }

            if (missing > 0)
            {
                items.Add(new GameHealthItem(Loc.T("隔离目录"),
                    Loc.F("隔离目录缺少 {0} 个本体文件（例如：{1}）。", missing, string.Join("、", sample)),
                    HealthLevel.Warn, HealthFixKind.SyncIsolation, Loc.T("补齐隔离目录")));
            }
            else
            {
                items.Add(new GameHealthItem(Loc.T("隔离目录"),
                    Loc.F("隔离目录可用：{0}", profileDir), HealthLevel.Pass));
            }
        }

        CheckPackageLayers(instance, baseDir, items);
    }

    private static void CheckPackageLayers(GameInstance instance, string baseDir, List<GameHealthItem> items)
    {
        try
        {
            var layers = PackageLayerService.List(instance);

            if (layers.Count == 0)
            {
                items.Add(new GameHealthItem(Loc.T("已安装包"),
                    Loc.T("当前实例没有已安装的包层。"), HealthLevel.Info));
                return;
            }

            var enabled = layers.Where(layer => layer.Enabled).ToList();
            var effectiveDir = Directory.Exists(instance.EffectiveGameDir) ? instance.EffectiveGameDir : baseDir;
            var missingFiles = new List<string>();
            var affectedLayers = new List<string>();

            foreach (var layer in enabled)
            {
                var layerHasMissing = false;

                foreach (var file in layer.Files)
                {
                    var relative = PathGuard.NormalizeRelative(file.Path);
                    if (relative.Length == 0) continue;

                    if (PathGuard.TryResolve(effectiveDir, relative, out var full) && File.Exists(full)) continue;

                    missingFiles.Add(relative);
                    layerHasMissing = true;
                }

                if (layerHasMissing && !affectedLayers.Contains(layer.PackageName, StringComparer.OrdinalIgnoreCase))
                    affectedLayers.Add(layer.PackageName);
            }

            var missingSources = new List<string>();
            foreach (var layer in enabled)
            {
                var type = PackageTypes.ParseOrNull(layer.PackageType);
                if (type is null) continue;

                if (PackageLibrary.FindByRecordName(type.Value, layer.SourceName) is not null) continue;
                if (PackageLibrary.FindByRecordName(type.Value, layer.PackageName) is not null) continue;

                missingSources.Add(layer.PackageName);
            }

            var conflicts = PackageLayerService.FindConflicts(instance);
            var issues = 0;

            if (missingFiles.Count > 0)
            {
                issues++;
                items.Add(new GameHealthItem(Loc.T("已启用包的文件"),
                    Loc.F("有 {0} 个已启用包的文件在隔离目录里缺失（涉及：{1}；例如：{2}）。",
                        missingFiles.Count,
                        string.Join("、", affectedLayers.Take(5)),
                        string.Join("、", missingFiles.Take(4))),
                    HealthLevel.Warn, HealthFixKind.ReapplyLayers, Loc.T("重新应用已启用包")));
            }

            if (missingSources.Count > 0)
            {
                issues++;
                items.Add(new GameHealthItem(Loc.T("已启用包的源文件"),
                    Loc.F("以下已启用包的源文件找不到了：{0}。需要重新导入这些包后才能再次启用。",
                        string.Join("、", missingSources.Take(8))),
                    HealthLevel.Warn));
            }

            if (conflicts.Count > 0)
            {
                issues++;
                items.Add(new GameHealthItem(Loc.T("包文件冲突"),
                    Loc.F("有 {0} 个文件被多个已启用包同时修改（例如：{1}）。可在包管理的「优先级设置」里调整。",
                        conflicts.Count, string.Join("、", conflicts.Take(3).Select(conflict => conflict.Path))),
                    HealthLevel.Warn));
            }

            if (issues == 0)
            {
                items.Add(new GameHealthItem(Loc.T("已启用包"),
                    enabled.Count > 0
                        ? Loc.F("已启用 {0} 个包，文件与源文件均正常。", enabled.Count)
                        : Loc.T("已安装的包层当前全部处于禁用状态。"),
                    enabled.Count > 0 ? HealthLevel.Pass : HealthLevel.Info));
            }
        }
        catch (Exception ex)
        {
            items.Add(new GameHealthItem(Loc.T("已启用包"),
                Loc.F("读取包层信息失败：{0}", ex.Message), HealthLevel.Warn));
        }
    }

    private static void CheckDisk(string baseDir, List<GameHealthItem> items)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(baseDir));
            if (string.IsNullOrWhiteSpace(root)) return;

            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;

            var free = drive.AvailableFreeSpace;
            items.Add(new GameHealthItem(Loc.T("磁盘空间"),
                free < MinimumFreeBytes
                    ? Loc.F("游戏所在磁盘仅剩 {0}，建议先清理空间。", BackupService.FormatSize(free))
                    : Loc.F("游戏所在磁盘剩余 {0}。", BackupService.FormatSize(free)),
                free < MinimumFreeBytes ? HealthLevel.Warn : HealthLevel.Pass));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("读取磁盘信息失败：{0}", ex.Message));
        }
    }

    private static void CheckPath(string baseDir, List<GameHealthItem> items)
    {
        var hasNonAscii = baseDir.Any(ch => ch > 127);
        if (!hasNonAscii && baseDir.Length <= 150) return;

        items.Add(new GameHealthItem(Loc.T("路径兼容性"),
            Loc.F("游戏目录包含中文 / 非 ASCII 字符或路径较长（{0} 个字符）；旧版引擎对这类路径兼容性较差，如遇到启动异常可尝试移到纯英文短路径。",
                baseDir.Length),
            HealthLevel.Info));
    }

    // ————— 修复 —————

    /// <summary>执行某个体检项对应的修复动作。</summary>
    public static InstanceResult ApplyFix(GameInstance instance, GameHealthItem item,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
        => ApplyFix(instance, item.Fix, item.FixWidth, item.FixHeight, progress, token);

    /// <summary>按修复类型执行修复；不需要修复的类型返回失败说明。</summary>
    public static InstanceResult ApplyFix(GameInstance instance, HealthFixKind fix, int width = 0, int height = 0,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        switch (fix)
        {
            case HealthFixKind.ResetKind:
            {
                var detected = GameLocator.DetectKind(instance.GameDir);
                if (detected is null)
                    return new InstanceResult(false, Loc.T("无法从目录特征判断这个实例的游戏类型。"));

                return InstanceManager.Update(instance.Id, newKind: detected.Value);
            }

            case HealthFixKind.ResetExecutable:
                return InstanceManager.Update(instance.Id, newExecutable: string.Empty);

            case HealthFixKind.SyncIsolation:
            {
                var result = IsolationService.SyncMissingFiles(instance);
                return new InstanceResult(result.Ok, result.Message);
            }

            case HealthFixKind.ReapplyLayers:
                return ReapplyEnabledLayers(instance, progress, token);

            case HealthFixKind.FixGameIni:
                return FixGameIni(instance, width <= 0 ? 1280 : width, height <= 0 ? 720 : height);

            default:
                return new InstanceResult(false, Loc.T("这一项不需要修复。"));
        }
    }

    /// <summary>重新应用已启用的包层：逐个禁用再启用，让隔离目录里缺失或被改坏的文件按包源恢复。</summary>
    private static InstanceResult ReapplyEnabledLayers(GameInstance instance,
        IProgress<ProgressSample>? progress, CancellationToken token)
    {
        if (!instance.IsolationEnabled)
            return new InstanceResult(false, Loc.T("只有开启版本隔离的实例才能重新应用包。"));

        var layers = PackageLayerService.List(instance)
            .Where(layer => layer.Enabled)
            .OrderBy(layer => layer.Sequence)
            .ToList();

        if (layers.Count == 0)
            return new InstanceResult(true, Loc.T("没有需要重新应用的已启用包。"));

        var done = 0;
        var failures = new List<string>();

        try
        {
            foreach (var layer in layers)
            {
                token.ThrowIfCancellationRequested();

                var type = PackageTypes.ParseOrNull(layer.PackageType);
                if (type is null) continue;

                var off = PackageLayerService.SetEnabled(instance, type.Value, layer.PackageName, false, null, token);
                if (!off.Success)
                {
                    failures.Add(Loc.F("{0}：{1}", layer.PackageName, off.Message));
                    continue;
                }

                var on = PackageLayerService.SetEnabled(instance, type.Value, layer.PackageName, true, null, token);
                if (!on.Success)
                {
                    failures.Add(Loc.F("{0}：{1}", layer.PackageName, on.Message));
                    continue;
                }

                done++;
                progress?.Report(new ProgressSample((double)done / layers.Count));
            }
        }
        catch (OperationCanceledException)
        {
            return new InstanceResult(false, Loc.T("重新应用已取消。"));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("重新应用已启用包失败：{0}", instance.Name), ex);
            return new InstanceResult(false, Loc.F("重新应用失败：{0}", ex.Message));
        }

        if (failures.Count > 0)
        {
            return new InstanceResult(false,
                Loc.F("已重新应用 {0} 个包，有 {1} 个失败：\n{2}", done, failures.Count,
                    string.Join("\n", failures.Take(6).Select(item => "  · " + item))));
        }

        Log.Info(Loc.F("已重新应用实例「{0}」的 {1} 个已启用包", instance.Name, done));
        return new InstanceResult(true, Loc.F("已重新应用 {0} 个已启用包。", done));
    }

    /// <summary>
    /// 修正游戏配置文件里的 [Video] 分辨率：修改前把原文件备份成 <c>.bak-时间戳</c>，
    /// 按字节保真（Latin1 往返）只改 ScreenWidth / ScreenHeight 两行，其余内容原样保留。
    /// </summary>
    public static InstanceResult FixGameIni(GameInstance instance, int width, int height)
    {
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        var baseDir = instance.GameDir;
        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
            return new InstanceResult(false, Loc.F("游戏目录不存在：{0}", baseDir));

        width = Math.Clamp(width, MinScreenWidth, MaxScreenWidth);
        height = Math.Clamp(height, MinScreenHeight, MaxScreenHeight);

        var file = FindConfigFile(baseDir, instance.Kind) ?? DefaultConfigPath(baseDir, instance.Kind);
        var backup = string.Empty;

        try
        {
            if (File.Exists(file))
            {
                backup = BuildBackupPath(file);
                File.Copy(file, backup, overwrite: false);
            }

            var original = File.Exists(file) ? Encoding.Latin1.GetString(File.ReadAllBytes(file)) : string.Empty;
            var newline = original.Contains("\r\n") ? "\r\n" : "\n";
            var hasTrailingNewline = original.EndsWith('\n');
            var lines = SplitLines(original).ToList();

            var sectionStart = -1;
            var sectionEnd = lines.Count;

            for (var i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                if (!trimmed.StartsWith('[') || !trimmed.EndsWith(']')) continue;

                var name = trimmed[1..^1].Trim();

                if (sectionStart >= 0)
                {
                    sectionEnd = i;
                    break;
                }

                if (string.Equals(name, "Video", StringComparison.OrdinalIgnoreCase)) sectionStart = i;
            }

            if (sectionStart < 0)
            {
                if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add(string.Empty);

                lines.Add("[Video]");
                lines.Add($"ScreenWidth={width}");
                lines.Add($"ScreenHeight={height}");
            }
            else
            {
                var inside = lines.Skip(sectionStart + 1).Take(sectionEnd - sectionStart - 1).ToList();
                var widthIndex = -1;
                var heightIndex = -1;

                for (var i = 0; i < inside.Count; i++)
                {
                    var line = inside[i];
                    var equals = line.IndexOf('=');
                    if (equals <= 0) continue;

                    var key = line[..equals].Trim();

                    if (string.Equals(key, "ScreenWidth", StringComparison.OrdinalIgnoreCase))
                    {
                        inside[i] = line[..(equals + 1)] + width;
                        widthIndex = i;
                    }
                    else if (string.Equals(key, "ScreenHeight", StringComparison.OrdinalIgnoreCase))
                    {
                        inside[i] = line[..(equals + 1)] + height;
                        heightIndex = i;
                    }
                }

                if (widthIndex < 0)
                {
                    inside.Insert(0, $"ScreenWidth={width}");
                    widthIndex = 0;
                    if (heightIndex >= 0) heightIndex++;
                }

                if (heightIndex < 0) inside.Insert(widthIndex + 1, $"ScreenHeight={height}");

                lines = [.. lines.Take(sectionStart + 1), .. inside, .. lines.Skip(sectionEnd)];
            }

            var result = string.Join(newline, lines) + (hasTrailingNewline || original.Length == 0 ? newline : string.Empty);
            File.WriteAllBytes(file, Encoding.Latin1.GetBytes(result));

            Log.Info(backup.Length > 0
                ? Loc.F("已修正游戏分辨率：{0}（{1}×{2}），原文件已备份为 {3}", Path.GetFileName(file), width, height, Path.GetFileName(backup))
                : Loc.F("已写入游戏分辨率设置：{0}（{1}×{2}）", Path.GetFileName(file), width, height));

            return new InstanceResult(true, backup.Length > 0
                ? Loc.F("已把 {0} 的分辨率改为 {1}×{2}，原文件已备份为 {3}。", Path.GetFileName(file), width, height, Path.GetFileName(backup))
                : Loc.F("已创建 {0} 并写入分辨率 {1}×{2}。", Path.GetFileName(file), width, height));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("修正游戏分辨率失败：{0}", file), ex);
            return new InstanceResult(false, Loc.F("修正游戏配置失败：{0}", ex.Message));
        }
    }

    // ————— 文件 / 配置读取辅助 —————

    private static string? FindConfigFile(string baseDir, GameKind kind)
    {
        string[] names = kind switch
        {
            GameKind.MentalOmega => ["RA2MO.ini", "ra2md.ini", "ra2.ini"],
            GameKind.YurisRevenge => ["ra2md.ini"],
            GameKind.OriginalRa2 => ["ra2.ini"],
            _ => ["ra2md.ini", "ra2.ini"]
        };

        return names.Select(name => Path.Combine(baseDir, name)).FirstOrDefault(File.Exists);
    }

    private static string DefaultConfigPath(string baseDir, GameKind kind) => Path.Combine(baseDir, kind switch
    {
        GameKind.MentalOmega => "RA2MO.ini",
        GameKind.OriginalRa2 => "ra2.ini",
        _ => "ra2md.ini"
    });

    /// <summary>读 [Video] 段的分辨率与窗口化；读不到的字段为 null / false。</summary>
    private static (bool HasSection, int? Width, int? Height, bool Windowed) ReadVideoSettings(string file)
    {
        try
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            var section = string.Empty;
            var hasSection = false;
            int? width = null;
            int? height = null;
            bool? windowedKey = null;
            bool? legacyWindowed = null;

            foreach (var raw in SplitLines(text))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    section = line[1..^1].Trim();
                    if (string.Equals(section, "Video", StringComparison.OrdinalIgnoreCase)) hasSection = true;
                    continue;
                }

                if (!string.Equals(section, "Video", StringComparison.OrdinalIgnoreCase)) continue;

                var equals = line.IndexOf('=');
                if (equals <= 0) continue;

                var key = line[..equals].Trim();
                var value = line[(equals + 1)..].Trim();

                if (string.Equals(key, "ScreenWidth", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, out var parsed)) width = parsed;
                }
                else if (string.Equals(key, "ScreenHeight", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, out var parsed)) height = parsed;
                }
                else if (string.Equals(key, "Video.Windowed", StringComparison.OrdinalIgnoreCase))
                {
                    windowedKey = IsTrue(value);
                }
                else if (string.Equals(key, "Windowed", StringComparison.OrdinalIgnoreCase))
                {
                    legacyWindowed = IsTrue(value);
                }
            }

            return (hasSection, width, height, windowedKey ?? legacyWindowed ?? false);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("读取游戏配置文件失败：{0}（{1}）", file, ex.Message));
            return (false, null, null, false);
        }
    }

    private static bool IsTrue(string value)
        => value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
           value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
           value.Equals("1", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> SplitLines(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(line => line.TrimEnd('\r'));

    private static string BuildBackupPath(string file)
    {
        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        var path = $"{file}.bak-{stamp}";

        for (var i = 1; File.Exists(path); i++)
            path = $"{file}.bak-{stamp}-{i}";

        return path;
    }

    private static int CountFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Count()
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static int CountTopFiles(string directory, string pattern)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).Count()
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsMutablePath(string relativePath)
    {
        var normalized = relativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var separator = normalized.IndexOf(Path.DirectorySeparatorChar);
        var top = separator >= 0 ? normalized[..separator] : string.Empty;
        return MutableTopDirectories.Contains(top);
    }

    /// <summary>读取 PE 文件的 COFF TimeDateStamp；文件不存在或格式不对返回 0。</summary>
    private static uint ReadPeTimestamp(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);

            if (stream.Length < 0x40) return 0;
            if (reader.ReadUInt16() != 0x5A4D) return 0;

            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset + 12 > stream.Length) return 0;

            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550) return 0;

            // PE 签名（4 字节）后是 COFF 头：Machine(2) + NumberOfSections(2) + TimeDateStamp(4)
            stream.Position = peOffset + 8;
            return stream.Position + 4 <= stream.Length ? reader.ReadUInt32() : 0;
        }
        catch
        {
            return 0;
        }
    }
}
