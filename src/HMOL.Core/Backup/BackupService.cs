using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.App;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Logging;
using HMOL.Core.Localization;

namespace HMOL.Core.Backup;

/// <summary>
/// 备份 / 还原 / 原版备份。目录与命名规则：
/// <list type="bullet">
/// <item>原版备份放 <c>backup\original</c> 下，按游戏类型分目录：<c>MO</c> / <c>RA2</c> / <c>YR</c>，
/// 其它 Mod 按实例放在 <c>Other\&lt;实例 Id&gt;</c>；旧版 <c>backup\MO</c> 会自动迁移到 <c>backup\original\MO</c>。</item>
/// <item>用户备份放 <c>backup\game\&lt;名称&gt;</c>，名称需通过校验（禁止 MO / mo / Mo / mO / 原版 等保留名）。</item>
/// <item>每个备份目录里可有 <c>backup_info.json</c> 元数据。</item>
/// </list>
/// 备份一律先写到临时目录、写完元数据后再整体搬到目标位置，避免半成品被当成可用备份；
/// 还原时先把目标目录现有内容搬进隔离区，失败或取消会搬回来。
/// </summary>
public static class BackupService
{
    /// <summary>原版备份根目录名：<c>backup\original</c>。</summary>
    public const string OriginalBackupRootName = "original";

    /// <summary>旧版原版备份目录名：<c>backup\MO</c>，读取时自动迁移。</summary>
    public const string LegacyOriginalBackupDirectoryName = "MO";

    /// <summary>用户备份目录根。</summary>
    public const string UserBackupRootName = "game";

    private static readonly object MigrationGate = new();

    /// <summary>备份元数据文件名。</summary>
    public const string BackupInfoFileName = DirectoryCopier.BackupInfoFileName;

    /// <summary>不允许作为用户备份名称的保留名（大小写变体逐字列出，与旧版一致）。</summary>
    private static readonly HashSet<string> ForbiddenNames = new(StringComparer.Ordinal)
    {
        "MO", "mo", "Mo", "mO",
        "原版", "原版游戏", "原版游戏备份",
        "MO.mo.mO"
    };

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        // 用户可能手工改过元数据，键名大小写不敏感
        PropertyNameCaseInsensitive = true,
        // 不转义中文，保证用户手工查看元数据时看得懂
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>备份根目录。</summary>
    public static string BackupRoot => Paths.Backup;

    /// <summary>原版备份根目录：<c>backup\original</c>。</summary>
    public static string OriginalBackupRoot => Path.Combine(BackupRoot, OriginalBackupRootName);

    /// <summary>某游戏类型（及其它 Mod 的实例）的原版备份目录。</summary>
    public static string OriginalBackupPathOf(GameKind kind, string? instanceId = null)
    {
        var root = OriginalBackupRoot;

        return kind switch
        {
            GameKind.MentalOmega => Path.Combine(root, "MO"),
            GameKind.OriginalRa2 => Path.Combine(root, "RA2"),
            GameKind.YurisRevenge => Path.Combine(root, "YR"),
            _ => Path.Combine(root, "Other",
                PathGuard.SanitizeFileName(string.IsNullOrWhiteSpace(instanceId) ? "unknown" : instanceId).Trim().TrimEnd('.'))
        };
    }

    /// <summary>指定实例对应的原版备份目录（会顺带迁移旧版 <c>backup\MO</c>）。</summary>
    public static string OriginalBackupPathOf(GameInstance instance)
    {
        MigrateLegacyOriginalBackup();
        return OriginalBackupPathOf(instance.Kind, instance.Id);
    }

    /// <summary>指定实例是否已有对应类型的原版备份。</summary>
    public static bool HasOriginalBackup(GameInstance instance) => Directory.Exists(OriginalBackupPathOf(instance));

    /// <summary>原版备份在界面上的名称。</summary>
    public static string OriginalDisplayName(GameKind kind, string? sourceInstance = null) => kind switch
    {
        GameKind.MentalOmega => Loc.T("心灵终结原版"),
        GameKind.OriginalRa2 => Loc.T("红警2原版"),
        GameKind.YurisRevenge => Loc.T("尤里的复仇原版"),
        _ => string.IsNullOrWhiteSpace(sourceInstance)
            ? Loc.T("其他Mod原版")
            : Loc.F("其他Mod原版（{0}）", sourceInstance)
    };

    /// <summary>
    /// 旧版把原版备份固定在 <c>backup\MO</c>；新版统一放到 <c>backup\original\MO</c>。
    /// 目标位置已经有备份时保留旧目录不动，避免覆盖用户数据。
    /// </summary>
    public static void MigrateLegacyOriginalBackup()
    {
        lock (MigrationGate)
        {
            try
            {
                var legacy = Path.Combine(BackupRoot, LegacyOriginalBackupDirectoryName);
                if (!Directory.Exists(legacy)) return;

                var target = OriginalBackupPathOf(GameKind.MentalOmega);
                if (Directory.Exists(target)) return;

                Directory.CreateDirectory(OriginalBackupRoot);
                Directory.Move(legacy, target);

                var info = ReadInfo(target);
                if (info is not null && info.GameKind is null)
                {
                    info.GameKind = GameKind.MentalOmega;
                    WriteInfo(target, info, touchCreatedAt: false);
                }

                Log.Info(Loc.F("已迁移旧版原版备份：{0} → {1}", legacy, target));
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("迁移旧版原版备份失败：{0}", ex.Message));
            }
        }
    }

    /// <summary>用户备份根目录：<c>backup\game</c>。</summary>
    public static string UserBackupRoot => Path.Combine(BackupRoot, UserBackupRootName);

    /// <summary>指定名称的用户备份目录：<c>backup\game\&lt;名称&gt;</c>。</summary>
    public static string PathOf(string name)
        => Path.Combine(UserBackupRoot, PathGuard.SanitizeFileName(name).Trim().TrimEnd('.'));

    /// <summary>校验备份名称（对应旧版 is_valid_backup_name）。</summary>
    public static bool IsValidName(string? name, out string error)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(name))
        {
            error = Loc.T("备份名称不能为空");
            return false;
        }

        var trimmed = name.Trim();

        if (trimmed.Length == 0)
        {
            error = Loc.T("备份名称不能仅包含空白字符");
            return false;
        }

        if (ForbiddenNames.Contains(trimmed))
        {
            error = Loc.F("备份名称「{0}」为系统保留名称，禁止使用。\n", trimmed) +
                    Loc.T("保留名称包括：MO / mo / Mo / mO / MO.mo.mO / 原版 / 原版游戏 / 原版游戏备份");
            return false;
        }

        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed.Any(char.IsControl))
        {
            error = Loc.T("备份名称包含非法字符，请避免使用：< > : \" / \\ | ? * 以及控制字符");
            return false;
        }

        if (trimmed.Length > 100)
        {
            error = Loc.T("备份名称过长（最大 100 字符）");
            return false;
        }

        return true;
    }

    /// <summary>读取备份目录的元数据；不存在或损坏返回 null。</summary>
    public static BackupInfo? ReadInfo(string backupDirectory)
    {
        var file = Path.Combine(backupDirectory, BackupInfoFileName);
        if (!File.Exists(file)) return null;

        try
        {
            return JsonSerializer.Deserialize<BackupInfo>(File.ReadAllText(file), Options);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("备份元数据解析失败：{0}（{1}）", file, ex.Message));
            return null;
        }
    }

    /// <summary>所有原版备份（按游戏类型分目录，含旧版迁移后的备份）。</summary>
    public static IReadOnlyList<BackupEntry> ListOriginals()
    {
        MigrateLegacyOriginalBackup();

        var result = new List<BackupEntry>();

        foreach (var (kind, directory) in EnumerateOriginalBackups())
        {
            var info = ReadInfo(directory);
            var name = OriginalDisplayName(kind, info?.SourceInstance);
            result.Add(BuildEntry(BackupKind.Original, name, directory, kind, info));
        }

        return result;
    }

    /// <summary>是否已经配置过任意一份原版备份（任意游戏类型 / 实例）。</summary>
    public static bool HasAnyOriginalBackup()
    {
        MigrateLegacyOriginalBackup();

        foreach (var _ in EnumerateOriginalBackups()) return true;

        return false;
    }

    /// <summary>枚举所有可用备份：原版备份排在最前，随后是用户备份。</summary>
    public static IReadOnlyList<BackupEntry> List()
    {
        MigrateLegacyOriginalBackup();

        var result = new List<BackupEntry>(ListOriginals());

        try
        {
            if (Directory.Exists(UserBackupRoot))
            {
                foreach (var directory in Directory.EnumerateDirectories(UserBackupRoot).OrderBy(path => path))
                    result.Add(BuildEntry(BackupKind.User, Path.GetFileName(directory), directory));
            }
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("枚举用户备份失败：{0}", UserBackupRoot), ex);
        }

        return result;
    }

    /// <summary>
    /// 备份一个游戏目录为用户备份（对应旧版 _backup_game）。
    /// overwrite 为 false 时，同名备份已存在直接失败，由调用方决定覆盖还是改名。
    /// </summary>
    public static BackupOutcome Backup(string sourceDirectory, string backupName,
        string sourceInstanceId = "", string sourceInstanceName = "",
        IReadOnlyDictionary<string, List<string>>? installedPackages = null, bool overwrite = false,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (!IsValidName(backupName, out var error)) return Fail(error);

        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            return Fail(Loc.F("源目录无效，无法备份：{0}", sourceDirectory));

        var name = backupName.Trim();
        var target = PathOf(name);

        if (Directory.Exists(target) && !overwrite)
            return Fail(Loc.F("已存在同名备份：{0}", target));

        var staging = Path.Combine(BackupRoot, $"staging_{DateTime.Now:yyyyMMdd_HHmmss_fff}");

        try
        {
            Directory.CreateDirectory(staging);

            var summary = DirectoryCopier.Copy(sourceDirectory, staging, CopyConflictPolicy.Overwrite,
                null, progress, token);

            if (summary.Total == 0)
            {
                TryDeleteDirectory(staging);
                return Fail(Loc.T("实例中没有可备份的文件"));
            }

            if (summary.AllFailed)
            {
                TryDeleteDirectory(staging);
                return Fail(Loc.F("备份失败：所有 {0} 个文件均无法复制", summary.Total));
            }

            if (token.IsCancellationRequested)
            {
                TryDeleteDirectory(staging);
                return new BackupOutcome(false, true, Loc.T("备份已取消"), 0, 0, 0);
            }

            // 完整性校验：文件数不能为 0；体积差异超过容差只记警告（源目录可能正在变化）。
            // 文件数直接用本次复制结果，避免再把整个备份目录扫描一遍。
            var sourceSize = DirectoryCopier.GetSize(sourceDirectory);
            var backupSize = DirectoryCopier.GetSize(staging);
            var fileCount = summary.Total - summary.Failed;

            if (fileCount == 0)
            {
                TryDeleteDirectory(staging);
                return Fail(Loc.T("备份完整性校验失败：备份目录为空"));
            }

            var tolerance = Math.Max(1024, sourceSize / 1000);
            if (sourceSize > 0 && Math.Abs(sourceSize - backupSize) > tolerance)
            {
                Log.Warn(Loc.F("备份体积与源目录不一致：源 {0} 字节，备份 {1} 字节", sourceSize, backupSize));
            }

            WriteInfo(staging, new BackupInfo
            {
                Type = "user",
                Name = name,
                SourceInstance = sourceInstanceName,
                SourceInstanceId = sourceInstanceId,
                SourcePath = sourceDirectory,
                FileCount = summary.Total,
                FailedCount = summary.Failed,
                SourceSizeBytes = sourceSize,
                BackupSizeBytes = backupSize,
                InstalledPackages = installedPackages is null
                    ? new()
                    : installedPackages.ToDictionary(pair => pair.Key, pair => pair.Value.ToList())
            });

            Publish(staging, target);
            progress?.Report(new ProgressSample(1));

            var sizeText = FormatSize(backupSize);
            var message = Loc.F("已备份到：\n{0}\n\n共 {1} 个文件，共 {2}", target, summary.Total, sizeText) +
                          (summary.Failed > 0 ? Loc.F("\n（其中 {0} 个文件复制失败）", summary.Failed) : string.Empty);

            Log.Info(Loc.F("备份完成：{0}，{1} 个文件，{2} → {3}", name, summary.Total, sizeText, target));

            return new BackupOutcome(true, false, message, summary.Total, summary.Failed, backupSize);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(staging);
            return new BackupOutcome(false, true, Loc.T("备份已取消"), 0, 0, 0);
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(staging);
            Log.Error(Loc.F("备份失败：{0}", backupName), ex);
            return Fail(Loc.F("备份失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 按实例的游戏类型备份原版游戏到 <c>backup\original\...</c>。
    /// overwrite 为 false 且该类型原版备份已存在时直接失败。
    /// </summary>
    public static BackupOutcome BackupOriginal(GameInstance instance, bool overwrite = false,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (instance is null) return Fail(Loc.T("未指定实例"));

        return BackupOriginalCore(instance.GameDir, instance.Kind, instance.Id, instance.Name,
            instance.EffectiveExecutable, overwrite, progress, token);
    }

    /// <summary>
    /// 直接按用户选择的目录备份原版（不要求先建实例）。类型由调用方识别或让用户选择；
    /// 「其它 Mod」按目录名作为独立备份名称放在 <c>backup\original\Other\&lt;目录名&gt;</c>。
    /// </summary>
    public static BackupOutcome BackupOriginalFromDirectory(string sourceDirectory, GameKind kind,
        bool overwrite = false, string? otherId = null, string? otherName = null,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        var folderName = string.Empty;

        try
        {
            if (!string.IsNullOrWhiteSpace(sourceDirectory))
                folderName = Path.GetFileName(Path.GetFullPath(sourceDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        }
        catch { }

        var id = kind == GameKind.Other
            ? PathGuard.SanitizeFileName(string.IsNullOrWhiteSpace(otherId) ? folderName : otherId).Trim().TrimEnd('.')
            : string.Empty;
        if (kind == GameKind.Other && id.Length == 0) id = "other";

        var name = kind == GameKind.Other
            ? (string.IsNullOrWhiteSpace(otherName) ? (string.IsNullOrWhiteSpace(folderName) ? id : folderName) : otherName)
            : GameKinds.DisplayName(kind);

        return BackupOriginalCore(sourceDirectory, kind, id, name, null, overwrite, progress, token);
    }

    private static BackupOutcome BackupOriginalCore(string sourceDirectory, GameKind kind, string instanceId,
        string sourceInstanceName, string? executable, bool overwrite,
        IProgress<ProgressSample>? progress, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            return Fail(Loc.F("源目录不存在：{0}", sourceDirectory));

        // 手动选择「其它 Mod」目录时没有可用的默认主程序名，不做扩展名校验
        var validate = !(kind == GameKind.Other && string.IsNullOrWhiteSpace(executable));
        if (validate && !GameLocator.IsGameDirectory(sourceDirectory, kind, executable))
        {
            var detail = kind == GameKind.MentalOmega
                ? Loc.T("所选目录不是有效的心灵终结游戏目录：\n") + sourceDirectory +
                  Loc.T("\n\n有效目录需满足：含 Mental_Omega 子目录，或目录/父目录内含 ") +
                  Loc.T("MentalOmegaClient.exe 或 \"Mental Omega.exe\"。")
                : Loc.F("所选目录不是有效的「{0}」游戏目录：\n{1}\n\n请检查目录中的游戏文件是否完整。",
                    GameKinds.DisplayName(kind), sourceDirectory);

            return Fail(detail);
        }

        var target = OriginalBackupPathOf(kind, instanceId);

        if (Directory.Exists(target) && !overwrite)
            return Fail(Loc.F("原版游戏备份已存在：{0}", target));

        var staging = Path.Combine(BackupRoot, $"staging_original_{DateTime.Now:yyyyMMdd_HHmmss_fff}");
        TryDeleteDirectory(staging);

        try
        {
            Directory.CreateDirectory(staging);

            var summary = DirectoryCopier.Copy(sourceDirectory, staging, CopyConflictPolicy.Overwrite,
                journal: null, progress, token);

            if (summary.Total == 0)
            {
                TryDeleteDirectory(staging);
                return Fail(Loc.T("所选目录没有可备份的文件"));
            }

            if (summary.AllFailed)
            {
                TryDeleteDirectory(staging);
                return Fail(Loc.F("备份失败：所有 {0} 个文件均无法复制", summary.Total));
            }

            if (token.IsCancellationRequested)
            {
                TryDeleteDirectory(staging);
                return new BackupOutcome(false, true, Loc.T("备份已取消"), 0, 0, 0);
            }

            if (summary.Failed > 0)
                Log.Warn(Loc.F("原版备份：有 {0}/{1} 个文件复制失败", summary.Failed, summary.Total));

            var backupSize = DirectoryCopier.GetSize(staging);

            WriteInfo(staging, new BackupInfo
            {
                Type = "original",
                Name = OriginalDisplayName(kind, sourceInstanceName),
                GameKind = kind,
                SourceInstance = sourceInstanceName,
                SourceInstanceId = instanceId,
                SourcePath = sourceDirectory,
                FileCount = summary.Total,
                FailedCount = summary.Failed,
                SourceSizeBytes = backupSize,
                BackupSizeBytes = backupSize
            });

            Publish(staging, target);
            progress?.Report(new ProgressSample(1));

            var message = Loc.F("原版游戏备份创建成功\n备份位置：{0}\n共 {1} 个文件", target, summary.Total) +
                          (summary.Failed > 0 ? Loc.F("\n（其中 {0} 个文件复制失败）", summary.Failed) : string.Empty);

            Log.Info(Loc.F("原版备份完成：{0} 个文件 → {1}", summary.Total, target));

            return new BackupOutcome(true, false, message, summary.Total, summary.Failed, backupSize);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(staging);
            return new BackupOutcome(false, true, Loc.T("备份已取消"), 0, 0, 0);
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(staging);
            Log.Error(Loc.T("原版备份失败"), ex);
            return Fail(Loc.F("备份失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 用备份覆盖目标游戏目录（对应旧版 _restore_game / 全量卸载的恢复）。
    /// 目标目录现有内容先整体搬进隔离区，复制失败或取消会原样搬回来。
    /// </summary>
    public static BackupOutcome Restore(string backupDirectory, string targetDirectory,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default,
        GameKind? kind = null, string? executable = null)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
            return Fail(Loc.F("备份目录不存在：{0}", backupDirectory));

        if (string.IsNullOrWhiteSpace(targetDirectory))
            return Fail(Loc.T("目标目录为空"));

        var target = PathGuard.NormalizeRoot(targetDirectory);
        if (target.Length == 0) return Fail(Loc.F("目标目录无法解析：{0}", targetDirectory));

        // 隔离区放目标同分区：跨盘时「把现有内容整体搬走」会退化成整目录复制
        var journal = new OperationJournal(Paths.ScratchFor(target));

        try
        {
            Directory.CreateDirectory(target);

            foreach (var entry in Directory.GetFileSystemEntries(target))
            {
                token.ThrowIfCancellationRequested();

                if (journal.MoveToQuarantine(entry) is null)
                    throw new IOException(Loc.F("无法移走目标目录现有内容：{0}", entry));
            }

            // 元数据文件不是游戏文件，不还原进游戏目录
            var summary = DirectoryCopier.Copy(backupDirectory, target, CopyConflictPolicy.Overwrite, journal,
                progress, token, excludeRelative: [BackupInfoFileName]);

            if (summary.Total == 0)
            {
                journal.Rollback();
                return Fail(Loc.T("备份内容为空，未恢复任何文件"));
            }

            if (summary.AllFailed)
            {
                journal.Rollback();
                return Fail(Loc.F("恢复失败：所有 {0} 个文件均无法复制", summary.Total));
            }

            if (token.IsCancellationRequested)
            {
                journal.Rollback();
                return new BackupOutcome(false, true, Loc.T("恢复已取消，已回滚本次改动"), 0, 0, 0);
            }

            journal.Commit();
            progress?.Report(new ProgressSample(1));

            var resolvedKind = kind ?? ReadInfo(backupDirectory)?.GameKind ?? GameKind.MentalOmega;
            var warning = GameLocator.IsGameDirectory(target, resolvedKind, executable)
                ? string.Empty
                : Loc.F("\n\n⚠️ 恢复后未能识别为有效的「{0}」游戏目录，请手动检查游戏文件是否完整。",
                    GameKinds.DisplayName(resolvedKind));

            Log.Info(Loc.F("恢复完成：{0} → {1}，{2} 个文件，失败 {3}", backupDirectory, target, summary.Total, summary.Failed));

            return new BackupOutcome(summary.Failed == 0, false,
                Loc.F("恢复成功\n共 {0} 个文件", summary.Total) +
                (summary.Failed > 0 ? Loc.F("\n（其中 {0} 个文件复制失败）", summary.Failed) : string.Empty) + warning,
                summary.Total, summary.Failed, summary.BytesCopied);
        }
        catch (OperationCanceledException)
        {
            journal.Rollback();
            return new BackupOutcome(false, true, Loc.T("恢复已取消，已回滚本次改动"), 0, 0, 0);
        }
        catch (Exception ex)
        {
            journal.Rollback();
            Log.Error(Loc.F("恢复失败：{0} → {1}", backupDirectory, target), ex);
            return Fail(Loc.F("恢复失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 抽样校验备份完整性（对应旧版 _verify_backup_integrity）：
    /// 随机抽最多 sampleSize 个文件逐个流式算 SHA256，读得通才算通过。
    /// </summary>
    public static BackupVerifyResult Verify(string backupDirectory, int sampleSize = 20,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
            return new BackupVerifyResult(0, 0, 0, Loc.T("备份目录不存在"));

        var files = DirectoryCopier.ListFiles(backupDirectory)
            .Where(relative => !string.Equals(relative, BackupInfoFileName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (files.Count == 0) return new BackupVerifyResult(0, 0, 0, Loc.T("备份目录为空"));

        var sample = files.Count <= sampleSize
            ? files
            : files.OrderBy(_ => Random.Shared.Next()).Take(sampleSize).ToList();

        var verified = 0;
        var missing = 0;
        var mismatched = 0;

        foreach (var relative in sample)
        {
            token.ThrowIfCancellationRequested();

            var full = Path.Combine(backupDirectory, relative.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(full))
            {
                missing++;
                continue;
            }

            try
            {
                if (ComputeHash(full).Length > 0) verified++;
                else mismatched++;
            }
            catch (Exception ex)
            {
                mismatched++;
                Log.Warn(Loc.F("备份校验读取失败：{0}（{1}）", full, ex.Message));
            }
        }

        return new BackupVerifyResult(verified, missing, mismatched, string.Empty);
    }

    /// <summary>人类可读的体积文字（对应旧版 _format_size）。</summary>
    public static string FormatSize(long bytes)
    {
        var value = (double)bytes;

        foreach (var unit in new[] { "B", "KB", "MB", "GB", "TB" })
        {
            if (value < 1024.0) return unit == "B" ? $"{(long)value} B" : $"{value:F1} {unit}";

            value /= 1024.0;
        }

        return $"{value:F1} PB";
    }

    // ————— 内部 —————

    private static IEnumerable<(GameKind Kind, string Path)> EnumerateOriginalBackups()
    {
        var root = OriginalBackupRoot;
        if (!Directory.Exists(root)) yield break;

        foreach (var (kind, name) in new[]
                 {
                     (GameKind.MentalOmega, "MO"),
                     (GameKind.OriginalRa2, "RA2"),
                     (GameKind.YurisRevenge, "YR")
                 })
        {
            var path = Path.Combine(root, name);
            if (Directory.Exists(path)) yield return (kind, path);
        }

        var otherRoot = Path.Combine(root, "Other");
        if (!Directory.Exists(otherRoot)) yield break;

        foreach (var path in Directory.EnumerateDirectories(otherRoot).OrderBy(path => path))
            yield return (GameKind.Other, path);
    }

    private static BackupEntry BuildEntry(BackupKind kind, string name, string directory,
        GameKind? gameKind = null, BackupInfo? info = null)
    {
        info ??= ReadInfo(directory);

        // 备份是只读快照：元数据里已有文件数与体积时直接使用，列表刷新不再逐个遍历大备份目录
        var hasFastInfo = info is { FileCount: > 0, BackupSizeBytes: > 0 };
        var fileCount = hasFastInfo
            ? info!.FileCount
            : info is { FileCount: > 0 } ? info.FileCount : DirectoryCopier.CountFiles(directory);
        var size = hasFastInfo ? info!.BackupSizeBytes : DirectoryCopier.GetSize(directory, excludeBackupInfo: true);

        DateTime? created = info?.CreatedAt;

        if (created is null)
        {
            try
            {
                created = Directory.GetLastWriteTime(directory);
            }
            catch
            {
                created = null;
            }
        }

        return new BackupEntry(kind, name, directory, created, fileCount, size,
            info?.SourceInstance ?? string.Empty, gameKind);
    }

    /// <summary>
    /// 先写临时目录，写完元数据再整体搬到目标位置。
    /// 同名旧备份不直接删，先改名放到一边：新备份搬失败时还能把它挪回去，避免新旧一起丢。
    /// </summary>
    private static void Publish(string staging, string target)
    {
        // Directory.Move 要求目标父目录已存在
        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? BackupRoot);

        var retired = target + ".old";
        TryDeleteDirectory(retired);

        if (Directory.Exists(target)) Directory.Move(target, retired);

        try
        {
            Directory.Move(staging, target);
        }
        catch
        {
            // 新备份没搬成：把旧备份原样挪回原位再抛，别让用户两份都没有
            if (Directory.Exists(retired) && !Directory.Exists(target))
            {
                try { Directory.Move(retired, target); } catch { }
            }

            throw;
        }

        TryDeleteDirectory(retired);
    }

    private static void WriteInfo(string directory, BackupInfo info, bool touchCreatedAt = true)
    {
        try
        {
            if (touchCreatedAt) info.CreatedAt = DateTime.Now;
            File.WriteAllText(Path.Combine(directory, BackupInfoFileName),
                JsonSerializer.Serialize(info, Options));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("写入备份元数据失败：{0}", directory), ex);
        }
    }

    private static string ComputeHash(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void TryDeleteDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;

        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("清理临时目录失败：{0}（{1}）", directory, ex.Message));
        }
    }

    private static BackupOutcome Fail(string message)
    {
        Log.Warn(Loc.F("备份操作失败：{0}", message));
        return new BackupOutcome(false, false, message, 0, 0, 0);
    }
}
