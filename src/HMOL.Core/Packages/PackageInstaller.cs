using System.Globalization;
using System.IO;
using HMOL.Core.App;
using HMOL.Core.Backup;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Logging;
using HMOL.Core.Localization;

namespace HMOL.Core.Packages;

/// <summary>安装目标描述：源在哪、要不要解压、落到哪。</summary>
/// <param name="SourcePath">包管理器目录里的源文件/目录。</param>
/// <param name="IsArchive">源是不是压缩包（按扩展名判断，与旧版一致）。</param>
/// <param name="TargetDirectory">复制落点目录。</param>
/// <param name="MergeIntoRoot">是否直接合并进游戏根目录（这类目标绝不整体替换目录）。</param>
public sealed record PackageTarget(string SourcePath, bool IsArchive, string TargetDirectory, bool MergeIntoRoot);

/// <summary>安装结果。</summary>
/// <param name="NeedsPassword">压缩包有密码，需要调用方提示用户输入（或重新输入）密码后再试一次。</param>
public sealed record InstallOutcome(bool Success, bool Cancelled, bool RolledBack,
    int TotalFiles, int FailedFiles, int SkippedFiles, string Message, bool NeedsPassword = false);

/// <summary>卸载结果。</summary>
public sealed record UninstallOutcome(bool Success, bool Cancelled, bool RolledBack,
    int DeletedFiles, int DeleteFailures, int RestoredFiles, int RestoreFailures,
    int CleanedDirectories, string Message);

/// <summary>安装前预览里的一行：文件相对路径，以及目标位置是否已经有同名文件。</summary>
public sealed record PreviewFile(string RelativePath, bool Exists);

/// <summary>
/// 安装前预览：不真正解压 / 复制，只列出会落进游戏目录的文件。
/// <paramref name="Error"/> 非空表示源不可读，此时文件列表为空。
/// </summary>
public sealed record PackagePreview(string PackageName, string TargetDirectory, int TotalFiles, int ExistingFiles,
    IReadOnlyList<PreviewFile> Files, string? Error);

/// <summary>
/// 插件包的安装与卸载。规则按旧版 <c>_install_package_impl</c> / <c>_uninstall_package*</c>：
/// <list type="bullet">
/// <item>压缩包先解压到临时目录；解压后若外面还套着一层（或多层）包装目录，会剥到真正的内容根
/// （旧版只剥一层，<c>Apra1\Apra2\文件</c> 这种会多出一个 Apra2 目录；遇到 MapsMO / INI / Resources
/// 这类游戏内容目录则停手，避免把地图铺错位置）。</item>
/// <item>单个 .map 文件装到 <c>Maps\Custom</c>；压缩包（含地图压缩包）解压后合并到游戏根目录；目录落到 <c>游戏目录\包名</c>；其它单文件落到 <c>游戏目录\同名文件</c>。</item>
/// <item>覆盖已有文件前留下 <c>.bak-&lt;时间戳&gt;</c> 备份。</item>
/// <item>全程登记痕迹，失败或取消时回滚本次已做的部分（旧版只有「全部失败就放弃」）。</item>
/// </list>
/// </summary>
public static class PackageInstaller
{
    /// <summary>包管理器里某个包的源路径。</summary>
    public static string SourcePathOf(PackageType type, string packageName)
        => Path.Combine(PackageTypes.DirectoryOf(type), packageName);

    /// <summary>描述安装目标（对应旧版 16504-16507 与 16684-16691）。</summary>
    public static PackageTarget Describe(GameInstance instance, PackageType type, string packageName)
    {
        var source = SourcePathOf(type, packageName);
        var isArchive = PackageTypes.IsArchiveFile(source);
        var gameDirectory = GameLocator.NormalizePath(instance.EffectiveGameDir);

        // 压缩包（含地图压缩包）一律解压合并到游戏根目录
        if (isArchive) return new PackageTarget(source, true, gameDirectory, true);

        // 单个 .map 文件装到 Maps\Custom
        if (type == PackageType.Map)
            return new PackageTarget(source, false, Path.Combine(gameDirectory, "Maps", "Custom"), true);

        // 目录 → 游戏目录\包名
        if (Directory.Exists(source)) return new PackageTarget(source, false, Path.Combine(gameDirectory, packageName), false);

        // 其它单文件 → 游戏目录\同名文件
        return new PackageTarget(source, false, gameDirectory, true);
    }

    /// <summary>
    /// 扫描来源与目标之间的文件级冲突（对应旧版 scan_install_conflicts）。
    /// 返回冲突文件的相对路径，最多 50 条。
    /// </summary>
    public static IReadOnlyList<string> ScanConflicts(string sourceRoot, string targetRoot)
    {
        var conflicts = new List<string>();

        if (!Directory.Exists(sourceRoot) || !Directory.Exists(targetRoot)) return conflicts;

        foreach (var relative in DirectoryCopier.ListFiles(sourceRoot))
        {
            if (conflicts.Count >= 50) break;

            var destination = Path.Combine(targetRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(destination)) conflicts.Add(relative);
        }

        return conflicts;
    }

    /// <summary>
    /// 安装前预览：列出本次会落进游戏目录的文件，并标出目标位置已存在的那些。
    /// 目录包按目录遍历；压缩包按条目名推算落点（外层包装目录的剥离规则与真实安装一致），
    /// 不会真的解压，所以对几个 GB 的包也只是一次读列表。
    /// </summary>
    public static PackagePreview Preview(GameInstance instance, PackageType type, string packageName)
    {
        try
        {
            var target = Describe(instance, type, packageName);

            if (!File.Exists(target.SourcePath) && !Directory.Exists(target.SourcePath))
            {
                return new PackagePreview(packageName, target.TargetDirectory, 0, 0, [],
                    Loc.F("包文件不存在：{0}", target.SourcePath));
            }

            List<string> relativeFiles;

            if (Directory.Exists(target.SourcePath))
            {
                relativeFiles = [.. DirectoryCopier.ListFiles(target.SourcePath)];
            }
            else if (target.IsArchive)
            {
                var entries = ArchiveExtractor.ListEntries(target.SourcePath, ArchiveEntryPreviewLimit);
                relativeFiles = [.. ArchiveExtractor.StripWrapperDirectories(entries)];
            }
            else
            {
                relativeFiles = [Path.GetFileName(target.SourcePath)];
            }

            if (target.IsArchive && relativeFiles.Count == 0)
            {
                return new PackagePreview(packageName, target.TargetDirectory, 0, 0, [],
                    Loc.T("读不出压缩包内的文件列表（加密包或格式不支持），仍可继续安装。"));
            }

            var files = new List<PreviewFile>(relativeFiles.Count);
            var existing = 0;

            foreach (var relative in relativeFiles)
            {
                var destination = Path.Combine(target.TargetDirectory,
                    relative.Replace('/', Path.DirectorySeparatorChar));

                var exists = File.Exists(destination);
                if (exists) existing++;

                files.Add(new PreviewFile(relative, exists));
            }

            return new PackagePreview(packageName, target.TargetDirectory, files.Count, existing, files, null);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("生成安装预览失败：{0}（{1}）", packageName, ex.Message));
            return new PackagePreview(packageName, string.Empty, 0, 0, [],
                Loc.F("生成安装预览失败：{0}", ex.Message));
        }
    }

    /// <summary>预览时最多读多少个压缩包条目，避免超大包把界面拖住。</summary>
    private const int ArchiveEntryPreviewLimit = 5000;

    /// <summary>安装一个包；成功时写入精确安装记录与实例的已安装列表。</summary>
    public static InstallOutcome Install(GameInstance instance, PackageType type, string packageName,
        CopyConflictPolicy policy = CopyConflictPolicy.Overwrite,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default, string? password = null)
    {
        var extractDirectory = string.Empty;
        var scratch = string.Empty;
        OperationJournal? journal = null;

        try
        {
            if (instance is null) return Fail(Loc.T("未指定实例"));
            if (string.IsNullOrWhiteSpace(packageName)) return Fail(Loc.T("包名为空"));

            if (!Directory.Exists(instance.EffectiveGameDir))
                return Fail(Loc.F("当前实例的游戏目录已不存在或被移动：{0}\n", instance.EffectiveGameDir) +
                            Loc.T("请检查游戏是否还在原位置，或更新实例路径。"));

            var target = Describe(instance, type, packageName);

            if (!File.Exists(target.SourcePath) && !Directory.Exists(target.SourcePath))
                return Fail(Loc.F("包文件不存在：{0}", target.SourcePath));

            // 解压暂存与隔离区都放在游戏目录所在分区：
            // 跨盘时 GB 级内容要先写到系统盘再复制过来（白写一遍，还可能写满系统盘），
            // 而隔离区的跨盘移动更会退化成整目录复制。
            scratch = Paths.ScratchFor(instance.EffectiveGameDir);

            // 分阶段计时：万一还慢，日志里能直接看出是解压还是铺入在耗时
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var extractMs = 0L;

            // 1) 压缩包先解压到临时目录
            var contentRoot = target.SourcePath;

            if (target.IsArchive)
            {
                token.ThrowIfCancellationRequested();

                extractDirectory = Path.Combine(scratch, $"install_{DateTime.Now:yyyyMMdd_HHmmss_fff}");
                Directory.CreateDirectory(extractDirectory);

                Log.Info(Loc.F("正在解压：{0} → {1}", target.SourcePath, extractDirectory));

                var extracted = ArchiveExtractor.Extract(target.SourcePath, extractDirectory,
                    progress is null ? null : new ProgressSpan(progress, 0, 0.85), token, password);

                if (!extracted.Success)
                {
                    TryDeleteDirectory(extractDirectory);

                    // 加密压缩包：把「要密码 / 密码不对」原样交给调用方，由界面去问用户
                    if (extracted.NeedsPassword)
                    {
                        return new InstallOutcome(false, false, false, 0, 0, 0,
                            extracted.Error ?? Loc.T("这个压缩包有密码，需要输入解压密码。"),
                            NeedsPassword: true);
                    }

                    return Fail(Loc.F("解压失败：{0}", extracted.Error));
                }

                if (!Directory.EnumerateFileSystemEntries(extractDirectory).Any())
                {
                    TryDeleteDirectory(extractDirectory);
                    return Fail(Loc.T("压缩包内容为空，未解压到任何文件"));
                }

                contentRoot = ArchiveExtractor.ResolveSingleTopDirectory(extractDirectory);
                extractMs = watch.ElapsedMilliseconds;
                watch.Restart();
            }

            // 2) 先算出本次会落到游戏目录的文件，覆盖前做快照
            var relativeFiles = ResolveTargetFiles(instance.EffectiveGameDir, contentRoot, target.TargetDirectory, packageName);
            var snapshot = InstallRecordStore.SnapshotExistingFiles(instance.EffectiveGameDir, relativeFiles);

            if (instance.IsolationEnabled)
            {
                // 先把被覆盖前的文件收进对象库，之后禁用/切换包时能快速还原旧内容
                PackageLayerService.EnsureInitialized(instance);
                PackageLayerService.CapturePreImages(instance, relativeFiles);
            }

            journal = new OperationJournal(scratch);

            // 3) 目录级替换：目标目录已存在时整体搬进隔离区，再铺新内容
            if (ShouldReplaceWholeDirectory(target, policy) && journal.MoveToQuarantine(target.TargetDirectory) is null)
                return Fail(Loc.F("目标目录已存在且无法替换：{0}", target.TargetDirectory));

            // 4) 铺到游戏目录（覆盖前留 .bak，未覆盖的登记为新建）。
            // 压缩包的内容是刚解压出来的暂存副本，同分区时逐文件改名就位，不再复制一遍字节。
            var summary = DirectoryCopier.Copy(contentRoot, target.TargetDirectory, policy, journal,
                progress is null ? null : new ProgressSpan(progress, target.IsArchive ? 0.85 : 0, 0.97), token,
                consumeSource: target.IsArchive);

            Log.Info(Loc.F("安装耗时：解压 {0} ms，铺入 {1} ms", extractMs, watch.ElapsedMilliseconds) +
                     Loc.F("（{0} 个文件，{1}）", summary.Total, BackupService.FormatSize(summary.BytesCopied)));

            if (summary.Total == 0)
            {
                journal.Rollback();
                return Fail(Loc.T("安装源中没有可复制的文件"));
            }

            if (summary.AllFailed)
            {
                journal.Rollback();
                return Fail(Loc.F("安装失败：所有 {0} 个文件均无法复制", summary.Total));
            }

            // 只要有一个文件没复制成功就整体回滚：覆盖前原文件已被挪进隔离区，
            // 继续当成功会让游戏目录出现「文件缺失」的半装状态。
            if (summary.Failed > 0)
            {
                journal.Rollback();
                return Fail(Loc.F("安装失败：{0} 个文件复制失败（共 {1} 个），已回滚本次安装",
                    summary.Failed, summary.Total));
            }

            if (token.IsCancellationRequested)
            {
                journal.Rollback();
                return new InstallOutcome(false, true, true, summary.Total, summary.Failed, summary.Skipped,
                    Loc.T("安装已取消，已回滚本次改动"));
            }

            // 5) 校验落点非空（对应旧版 _dir_file_count(target) == 0）
            if (DirectoryCopier.CountFiles(target.TargetDirectory) == 0)
            {
                journal.Rollback();
                return Fail(Loc.T("安装后目标目录为空，可能复制失败"));
            }

            // 6) 记录安装结果
            var recordName = RecordNameOf(packageName, target.IsArchive);

            instance.AddInstalled(type, recordName);
            InstanceStore.Save(instance);

            var saved = InstallRecordStore.Save(new InstallRecord
            {
                PackageType = PackageTypes.DirectoryNameOf(type),
                PackageName = recordName,
                SourceArchive = target.IsArchive ? packageName : string.Empty,
                InstanceId = instance.Id,
                InstanceName = instance.Name,
                Files = relativeFiles,
                OriginalSnapshot = snapshot
            });

            journal.Commit();
            progress?.Report(new ProgressSample(1));

            var message = Loc.F("已安装：{0}\n共处理 {1} 个文件", recordName, summary.Total) +
                          (summary.Skipped > 0 ? Loc.F("（跳过已存在 {0} 个）", summary.Skipped) : string.Empty) +
                          (summary.Failed > 0 ? Loc.F("\n其中 {0} 个文件复制失败，已跳过", summary.Failed) : string.Empty);

            if (!saved)
            {
                message += Loc.T("\n\n⚠️ 文件已装到游戏目录，但安装记录写入失败：") +
                           Loc.T("重启后「已安装」列表可能不显示该包，也无法精确卸载。");
            }

            if (instance.IsolationEnabled)
            {
                try
                {
                    var sourceName = target.IsArchive ? packageName : recordName;
                    PackageLayerService.RecordInstalledLayer(instance, type, recordName, sourceName, relativeFiles);
                }
                catch (Exception layerEx)
                {
                    Log.Error(Loc.F("写入包层记录失败：{0}", recordName), layerEx);
                    message += Loc.T("\n\n⚠️ 包层记录写入失败，该包暂时无法在包管理页启用/禁用。");
                }
            }

            Log.Info(Loc.F("安装完成：{0}（{1}），", recordName, PackageTypes.DirectoryNameOf(type)) +
                     Loc.F("{0} 个文件，失败 {1}", summary.Total, summary.Failed));

            return new InstallOutcome(true, false, false, summary.Total, summary.Failed, summary.Skipped, message);
        }
        catch (OperationCanceledException)
        {
            journal?.Rollback();
            return new InstallOutcome(false, true, true, 0, 0, 0, Loc.T("安装已取消，已回滚本次改动"));
        }
        catch (Exception ex)
        {
            journal?.Rollback();
            Log.Error(Loc.F("安装失败：{0}", packageName), ex);
            return Fail(Loc.F("安装失败：{0}", ex.Message));
        }
        finally
        {
            TryDeleteDirectory(extractDirectory);
            Paths.CleanupScratch(scratch);
        }
    }

    /// <summary>
    /// 卸载一个包：
    /// <list type="bullet">
    /// <item>单个 .map 文件：直接从 <c>Maps\Custom</c> 删除，不需要原版备份。</item>
    /// <item>有精确安装记录：只删这个包的文件，被它覆盖掉的原版文件从该实例类型对应的原版备份还原。</item>
    /// <item>没有记录：全量恢复（清空游戏目录后从该实例类型对应的原版备份复制），可用 allowFullRestore 禁止。</item>
    /// </list>
    /// </summary>
    public static UninstallOutcome Uninstall(GameInstance instance, PackageType type, string packageName,
        bool allowFullRestore = true, IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        try
        {
            if (instance is null) return FailUninstall(Loc.T("未指定实例"));
            if (string.IsNullOrWhiteSpace(packageName)) return FailUninstall(Loc.T("包名为空"));

            if (!Directory.Exists(instance.EffectiveGameDir))
                return FailUninstall(Loc.F("当前实例的游戏目录已不存在或被移动：{0}", instance.EffectiveGameDir));

            var isArchive = PackageTypes.IsArchiveExtension(Path.GetExtension(packageName));

            if (type == PackageType.Map && !isArchive)
                return UninstallMap(instance, packageName, progress, token);

            var record = FindRecord(instance, type, packageName);

            // 有精确安装记录时只删这个包自己的文件，不依赖原版备份
            if (record is { Files.Count: > 0 })
                return UninstallSelective(instance, type, packageName, record, progress, token);

            var originalBackupPath = BackupService.OriginalBackupPathOf(instance);

            if (!Directory.Exists(originalBackupPath))
                return FailUninstall(Loc.F("未找到「{0}」原版游戏备份。请先在「实例管理」→「原版备份」页配置原版备份，把原版游戏备份到：\n{1}",
                                         GameKinds.DisplayName(instance.Kind), originalBackupPath) +
                                     Loc.T("\n\n原版备份是按包卸载、恢复原版状态的必要条件。"));

            if (!allowFullRestore)
                return FailUninstall(Loc.T("未找到该包的精确安装记录，且当前不允许全量恢复原版。"));

            return UninstallFull(instance, progress, token);
        }
        catch (OperationCanceledException)
        {
            return new UninstallOutcome(false, true, true, 0, 0, 0, 0, 0, Loc.T("卸载已取消，已回滚本次改动"));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("卸载失败：{0}", packageName), ex);
            return FailUninstall(Loc.F("卸载失败：{0}", ex.Message));
        }
    }

    // ————— 按文件卸载 / 按时间点回退 —————

    /// <summary>游戏目录里一个可回退的时间点：一次操作留下的 <c>.bak-&lt;时间戳&gt;</c> 分组。</summary>
    /// <param name="Stamp">时间戳（yyyyMMddHHmmss），回退时按它匹配。</param>
    /// <param name="Time">本地时间，界面直接显示。</param>
    /// <param name="FileCount">该时间点留下的备份文件数。</param>
    /// <param name="SizeBytes">该时间点备份文件的总字节数。</param>
    /// <param name="Samples">前几个文件的相对路径，供界面展示。</param>
    public sealed record RevertPoint(string Stamp, DateTime Time, int FileCount, long SizeBytes, IReadOnlyList<string> Samples);

    /// <summary>覆盖文件时留下的备份文件名里那一段分隔符。</summary>
    private const string BakMarker = ".bak-";

    /// <summary>
    /// 按选定的文件卸载：只处理用户勾选的那几个文件，其余包与文件一律不动。
    /// 安装记录跟着缩减——全勾完就删掉记录，只勾一部分则记录里保留剩下的，方便之后再卸。
    /// 被这些文件覆盖掉的原版文件，从该实例类型对应的原版备份还原回去。
    /// </summary>
    public static UninstallOutcome UninstallFiles(GameInstance instance, PackageType type, string packageName,
        IReadOnlyCollection<string> files, IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        try
        {
            if (instance is null) return FailUninstall(Loc.T("未指定实例"));
            if (string.IsNullOrWhiteSpace(packageName)) return FailUninstall(Loc.T("包名为空"));
            if (files is null || files.Count == 0) return FailUninstall(Loc.T("没有勾选任何文件"));

            if (!Directory.Exists(instance.EffectiveGameDir))
                return FailUninstall(Loc.F("当前实例的游戏目录已不存在或被移动：{0}", instance.EffectiveGameDir));

            var record = FindRecord(instance, type, packageName);

            if (record is not { Files.Count: > 0 })
                return FailUninstall(Loc.T("这个包没有精确安装记录，无法按文件删除。请改用「按包卸载」或「全量恢复原版」。"));

            // 只认记录里确实存在的文件：界面传来的路径一律不当依据
            var wanted = files
                .Select(PathGuard.NormalizeRelative)
                .Where(item => item.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var selected = record.Files
                .Where(item => wanted.Contains(PathGuard.NormalizeRelative(item)))
                .ToList();

            if (selected.Count == 0)
                return FailUninstall(Loc.T("勾选的文件都不在该包的安装记录里，已取消。"));

            return RunSelective(instance, type, packageName, record, selected, progress, token);
        }
        catch (OperationCanceledException)
        {
            return new UninstallOutcome(false, true, true, 0, 0, 0, 0, 0, Loc.T("卸载已取消，已回滚本次改动"));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("按文件卸载失败：{0}", packageName), ex);
            return FailUninstall(Loc.F("按文件卸载失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 列出游戏目录里所有可回退的时间点。来源是各次安装 / 还原覆盖文件时留下的
    /// <c>&lt;文件&gt;.bak-&lt;yyyyMMddHHmmss&gt;[-n]</c>：同一时间戳归为一个时间点，按时间倒序返回。
    /// </summary>
    public static IReadOnlyList<RevertPoint> ListRevertPoints(GameInstance instance)
    {
        var result = new List<RevertPoint>();

        if (instance is null || !Directory.Exists(instance.EffectiveGameDir)) return result;

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*" + BakMarker + "*", SearchOption.AllDirectories))
            {
                var stamp = StampOf(file);
                if (stamp is null) continue;

                if (!groups.TryGetValue(stamp, out var list))
                {
                    list = [];
                    groups[stamp] = list;
                }

                list.Add(file);

                try { sizes[stamp] = (sizes.TryGetValue(stamp, out var size) ? size : 0) + new FileInfo(file).Length; }
                catch { /* 读不到就按 0 计 */ }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("扫描可回退时间点失败：{0}", ex.Message));
            return result;
        }

        foreach (var (stamp, files) in groups)
        {
            if (!TryParseStamp(stamp, out var time)) continue;

            result.Add(new RevertPoint(stamp, time, files.Count,
                sizes.TryGetValue(stamp, out var size) ? size : 0,
                files.Take(5).Select(item => Path.GetRelativePath(root, item).Replace('\\', '/')).ToList()));
        }

        return result.OrderByDescending(item => item.Time).ToList();
    }

    /// <summary>
    /// 删除指定的时间点备份（<c>.bak-&lt;时间戳&gt;</c> 文件），用于清理越积越多的旧备份。
    /// 备份一删就再也回不到那个时间点，调用前必须让用户确认。返回实际删除与失败的文件数。
    /// </summary>
    public static (int Deleted, int Failed) DeleteRevertPoints(GameInstance instance, IReadOnlyCollection<string> stamps)
    {
        if (instance is null || stamps is null || stamps.Count == 0) return (0, 0);

        var wanted = stamps
            .Where(stamp => !string.IsNullOrWhiteSpace(stamp))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (wanted.Count == 0) return (0, 0);
        if (!Directory.Exists(instance.EffectiveGameDir)) return (0, 0);

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var deleted = 0;
        var failed = 0;

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*" + BakMarker + "*", SearchOption.AllDirectories))
            {
                var stamp = StampOf(file);
                if (stamp is null || !wanted.Contains(stamp)) continue;

                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Warn(Loc.F("删除备份文件失败：{0}（{1}）", file, ex.Message));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("清理备份失败：{0}", ex.Message));
        }

        Log.Info(Loc.F("已清理 {0} 个时间点的备份：删除 {1} 个文件，失败 {2} 个", wanted.Count, deleted, failed));

        return (deleted, failed);
    }

    /// <summary>
    /// 回退到某个时间点：把该时间点留下的所有 <c>.bak-&lt;时间戳&gt;</c> 复制回各自的原位置。
    /// 目标文件当前内容会被替换掉——这正是「回退」的语义，所以调用前必须让用户确认。
    /// 备份文件本身保留（万一又要回到回退前），整个过程可取消、失败可整体回滚。
    /// </summary>
    public static UninstallOutcome RevertToPoint(GameInstance instance, string stamp,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        try
        {
            if (instance is null) return FailUninstall(Loc.T("未指定实例"));
            if (string.IsNullOrWhiteSpace(stamp)) return FailUninstall(Loc.T("未指定要回退的时间点"));

            if (!Directory.Exists(instance.EffectiveGameDir))
                return FailUninstall(Loc.F("当前实例的游戏目录已不存在或被移动：{0}", instance.EffectiveGameDir));

            var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
            var pairs = new List<(string Backup, string Target)>();

            foreach (var file in Directory.EnumerateFiles(root, "*" + BakMarker + "*", SearchOption.AllDirectories))
            {
                if (!string.Equals(StampOf(file), stamp, StringComparison.OrdinalIgnoreCase)) continue;

                var target = file[..file.LastIndexOf(BakMarker, StringComparison.Ordinal)];
                if (target.Length == 0) continue;

                pairs.Add((file, target));
            }

            if (pairs.Count == 0)
                return FailUninstall(Loc.T("这个时间点已经没有可回退的备份文件了（可能已被清理或恢复过）。"));

            var journal = new OperationJournal(Paths.ScratchFor(instance.EffectiveGameDir));
            var restored = 0;
            var failed = 0;

            // 记录这次到底还原了哪些文件（相对游戏目录），回退完据此判断哪些包的安装被整体撤销了
            var restoredTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                for (var i = 0; i < pairs.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    progress?.Report(new ProgressSample((double)i / pairs.Count));

                    var (backup, target) = pairs[i];

                    try
                    {
                        var directory = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                        // 现有内容先搬进隔离区：提交=真删掉，回滚=原样搬回来
                        if (File.Exists(target))
                        {
                            journal.MoveToQuarantine(target);
                            if (File.Exists(target))
                            {
                                failed++;
                                Log.Warn(Loc.F("回退时无法移走现有文件，已跳过：{0}", target));
                                continue;
                            }
                        }

                        journal.TrackCreated(target);
                        DirectoryCopier.CopyFile(backup, target);
                        restored++;
                        restoredTargets.Add(PathGuard.NormalizeRelative(Path.GetRelativePath(root, target)));
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Log.Error(Loc.F("回退文件失败：{0}", target), ex);
                    }
                }

                if (token.IsCancellationRequested)
                {
                    journal.Rollback();
                    return new UninstallOutcome(false, true, true, 0, 0, restored, failed, 0, Loc.T("回退已取消，已回滚本次改动"));
                }

                journal.Commit();
                progress?.Report(new ProgressSample(1));

                // 回退把某次安装覆盖的原版文件还原之后，那次安装等于被撤销了：
                // 顺手把它新建的文件删掉，并从「已安装」列表与安装记录里移除，避免列表与实际不符。
                var revertedPackages = MarkRevertedPackagesUninstalled(instance, restoredTargets);

                Log.Info(Loc.F("按时间点回退完成：{0}，恢复 {1} 个文件，失败 {2}，撤销 {3} 个包", stamp, restored, failed, revertedPackages));

                var warning = instance.IsValid
                    ? string.Empty
                    : Loc.T("\n⚠️ 回退后未能识别为有效的心灵终结游戏目录，请手动检查游戏文件。");

                return new UninstallOutcome(failed == 0, false, false, 0, 0, restored, failed, 0,
                    Loc.F("已回退到 {0}\n恢复文件：{1} 个（失败 {2}）\n", FormatStamp(stamp), restored, failed) +
                    (revertedPackages > 0
                        ? Loc.F("该时间点安装的 {0} 个包已被整体撤销：已从「已安装」列表移除并删除安装记录。\n", revertedPackages)
                        : string.Empty) +
                    Loc.T("备份文件仍保留在游戏目录里（.bak- 开头的文件），确认没问题后可以自行删除。") + warning);
            }
            catch
            {
                journal.Rollback();
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            return new UninstallOutcome(false, true, true, 0, 0, 0, 0, 0, Loc.T("回退已取消，已回滚本次改动"));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("按时间点回退失败：{0}", stamp), ex);
            return FailUninstall(Loc.F("按时间点回退失败：{0}", ex.Message));
        }
    }

    /// <summary>从 <c>xxx.bak-20261002120000</c> / <c>xxx.bak-20261002120000-1</c> 里取出时间戳；不是这个形式返回 null。</summary>
    private static string? StampOf(string file)
    {
        var name = Path.GetFileName(file);
        var index = name.LastIndexOf(BakMarker, StringComparison.Ordinal);
        if (index < 0) return null;

        var tail = name[(index + BakMarker.Length)..];

        // 同一秒内多次备份会加 -1 / -2 这样的去重后缀
        var dash = tail.IndexOf('-');
        if (dash >= 0) tail = tail[..dash];

        return tail.Length == 14 && tail.All(char.IsAsciiDigit) ? tail : null;
    }

    private static bool TryParseStamp(string stamp, out DateTime time)
        => DateTime.TryParseExact(stamp, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out time);

    /// <summary>时间戳转成人看的时间（解析不了就原样显示）。</summary>
    private static string FormatStamp(string stamp)
        => TryParseStamp(stamp, out var time) ? time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : stamp;

    /// <summary>
    /// 回退后收拾安装记录：某个包「覆盖过的原版文件」若全部在这次回退里被还原，
    /// 说明这次安装被整体撤销了——把它新建的文件删掉，再从「已安装」列表与安装记录里移除。
    /// 返回被撤销的包数量。找不到对应记录时不做任何事（旧记录 / 备份已被清理的情况）。
    /// </summary>
    private static int MarkRevertedPackagesUninstalled(GameInstance instance, IReadOnlySet<string> restoredTargets)
    {
        if (restoredTargets.Count == 0) return 0;

        var removed = 0;
        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);

        foreach (var record in InstallRecordStore.List(instance))
        {
            // 只认「覆盖过原版文件」的包：它的覆盖文件全部被还原，才算这次安装被整体撤销
            if (record.OriginalSnapshot.Count == 0) continue;
            if (!record.OriginalSnapshot.Keys.All(key => restoredTargets.Contains(PathGuard.NormalizeRelative(key)))) continue;

            var type = PackageTypes.ParseOrNull(record.PackageType);
            if (type is null) continue;

            // 删除这次安装新建、回退还原不到的文件（快照里没有的 = 当初新建的）
            foreach (var file in record.Files)
            {
                var relative = PathGuard.NormalizeRelative(file);

                if (record.OriginalSnapshot.ContainsKey(relative)) continue;
                if (!PathGuard.TryResolve(root, relative, out var full)) continue;

                try
                {
                    if (File.Exists(full)) File.Delete(full);
                }
                catch (Exception ex)
                {
                    Log.Warn(Loc.F("回退时删除新建文件失败：{0}（{1}）", full, ex.Message));
                }
            }

            RemoveInstalledNames(instance, type.Value, record.PackageName);
            InstallRecordStore.Delete(instance, type.Value, record.PackageName);
            removed++;

            Log.Info(Loc.F("回退已撤销该时间点安装的包：{0}（{1}）", record.PackageName, record.PackageType));
        }

        return removed;
    }

    // ————— 选择性卸载 —————

    private static UninstallOutcome UninstallSelective(GameInstance instance, PackageType type,
        string packageName, InstallRecord record, IProgress<ProgressSample>? progress, CancellationToken token)
        => RunSelective(instance, type, packageName, record, record.Files, progress, token);

    /// <summary>
    /// 选择性卸载的公共实现。<paramref name="files"/> 是要删掉的那部分文件：
    /// 传整个 <c>record.Files</c> 就是整包卸载，传子集就是「按文件删除」，安装记录跟着缩减。
    /// </summary>
    private static UninstallOutcome RunSelective(GameInstance instance, PackageType type,
        string packageName, InstallRecord record, IReadOnlyList<string> files,
        IProgress<ProgressSample>? progress, CancellationToken token)
    {
        var journal = new OperationJournal(Paths.ScratchFor(instance.EffectiveGameDir));
        var targetRoot = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var originalBackup = BackupService.OriginalBackupPathOf(instance);

        var deleted = 0;
        var deleteFailed = 0;
        var restored = 0;
        var restoreFailed = 0;
        var handled = new List<string>();
        var toRestore = new List<string>();

        // 没删掉的文件要从安装记录里保留下来，否则「已安装」项被清掉后就再也卸不掉它们
        var failedFiles = new List<string>();

        try
        {
            // 1) 该包的文件搬进隔离区：提交=真删除，回滚=原样搬回
            foreach (var relative in files)
            {
                token.ThrowIfCancellationRequested();

                var normalized = PathGuard.NormalizeRelative(relative);
                if (normalized.Length == 0) continue;

                if (!PathGuard.TryResolve(targetRoot, normalized, out var full) ||
                    !PathGuard.IsInside(targetRoot, full))
                {
                    Log.Warn(Loc.F("安装记录里的路径不合法，已跳过：{0}", relative));
                    continue;
                }

                handled.Add(normalized);

                if (!File.Exists(full)) continue;

                if (journal.MoveToQuarantine(full) is null)
                {
                    deleteFailed++;
                    failedFiles.Add(normalized);
                    continue;
                }

                deleted++;

                var backupFile = Path.Combine(originalBackup,
                    normalized.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(backupFile)) toRestore.Add(normalized);
            }

            // 2) 自下而上清理空目录
            var cleaned = DirectoryCopier.CleanEmptyDirectories(targetRoot, handled);

            // 3) 从对应类型的原版备份还原被覆盖掉的原版文件
            foreach (var relative in toRestore)
            {
                token.ThrowIfCancellationRequested();

                var source = Path.Combine(originalBackup,
                    relative.Replace('/', Path.DirectorySeparatorChar));

                if (!PathGuard.TryResolve(targetRoot, relative, out var destination)) continue;

                try
                {
                    var directory = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    journal.TrackCreated(destination);
                    DirectoryCopier.CopyFile(source, destination);
                    restored++;
                }
                catch (Exception ex)
                {
                    restoreFailed++;
                    Log.Error(Loc.F("还原原版文件失败：{0}", relative), ex);
                }
            }

            if (token.IsCancellationRequested)
            {
                journal.Rollback();
                return new UninstallOutcome(false, true, true, deleted, deleteFailed, restored, restoreFailed,
                    cleaned, Loc.T("卸载已取消，已回滚本次改动"));
            }

            // 4) 更新已安装列表与安装记录：只删了一部分就缩减记录，全删完才整条清掉。
            // 删除失败的文件必须留在记录里，不然它们就变成「没有出处的孤儿」。
            var remaining = record.Files
                .Where(item =>
                {
                    var normalizedItem = PathGuard.NormalizeRelative(item);
                    var targeted = files.Any(f =>
                        string.Equals(PathGuard.NormalizeRelative(f), normalizedItem,
                            StringComparison.OrdinalIgnoreCase));
                    var failed = failedFiles.Any(f =>
                        string.Equals(f, normalizedItem, StringComparison.OrdinalIgnoreCase));

                    return !targeted || failed;
                })
                .ToList();

            if (remaining.Count == 0 && deleteFailed == 0)
            {
                RemoveInstalledNames(instance, type, packageName);
                InstallRecordStore.Delete(instance, type, packageName);
            }
            else if (remaining.Count > 0)
            {
                record.Files = remaining;
                record.Normalize();
                InstallRecordStore.Save(record);
            }

            journal.Commit();
            progress?.Report(new ProgressSample(1));

            var warning = instance.IsValid
                ? string.Empty
                : Loc.T("\n⚠️ 卸载后未能识别为有效的心灵终结游戏目录，请手动检查游戏文件。");

            Log.Info(Loc.F("精确卸载完成：{0}，删除 {1}（失败 {2}），", packageName, deleted, deleteFailed) +
                     Loc.F("还原原版 {0}（失败 {1}），清理空目录 {2}", restored, restoreFailed, cleaned));

            return new UninstallOutcome(deleteFailed == 0 && restoreFailed == 0, false, false,
                deleted, deleteFailed, restored, restoreFailed, cleaned,
                Loc.F("精确卸载完成\n包名：{0}\n删除文件：{1} 个（失败 {2}）\n", packageName, deleted, deleteFailed) +
                Loc.F("还原原版：{0} 个（失败 {1}）\n清理空目录：{2} 个", restored, restoreFailed, cleaned) +
                (remaining.Count > 0
                    ? Loc.F("\n\n该包仍有 {0} 个文件留在游戏目录，安装记录已保留，随时可以再卸。", remaining.Count)
                    : string.Empty) + warning);
        }
        catch
        {
            journal.Rollback();
            throw;
        }
    }

    // ————— 全量恢复原版 —————

    private static UninstallOutcome UninstallFull(GameInstance instance, IProgress<ProgressSample>? progress, CancellationToken token)
    {
        var targetRoot = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var journal = new OperationJournal(Paths.ScratchFor(instance.EffectiveGameDir));

        try
        {
            Directory.CreateDirectory(targetRoot);

            // 1) 现有内容整体搬进隔离区（旧版是直接删除；搬走才能在失败时搬回来）
            foreach (var entry in Directory.GetFileSystemEntries(targetRoot))
            {
                token.ThrowIfCancellationRequested();

                if (journal.MoveToQuarantine(entry) is null)
                    throw new IOException(Loc.F("无法移走现有内容：{0}", entry));
            }

            // 2) 从对应类型的原版备份复制
            var summary = DirectoryCopier.Copy(BackupService.OriginalBackupPathOf(instance), targetRoot,
                CopyConflictPolicy.Overwrite, journal,
                progress is null ? null : new ProgressSpan(progress, 0.05, 0.95), token);

            if (summary.Total == 0 || summary.AllFailed)
            {
                journal.Rollback();

                return FailUninstall(summary.Total == 0
                    ? Loc.T("原版备份为空，未恢复任何文件")
                    : Loc.F("卸载失败：所有 {0} 个文件均无法复制", summary.Total));
            }

            if (token.IsCancellationRequested)
            {
                journal.Rollback();
                return new UninstallOutcome(false, true, true, 0, 0, 0, 0, 0, Loc.T("卸载已取消，已回滚本次改动"));
            }

            // 3) 清空已安装列表与安装记录
            instance.ClearInstalled();
            InstanceStore.Save(instance);
            InstallRecordStore.DeleteAll(instance);

            journal.Commit();
            progress?.Report(new ProgressSample(1));

            var warning = instance.IsValid
                ? string.Empty
                : Loc.T("\n⚠️ 恢复后未能识别为有效的心灵终结游戏目录，请手动检查游戏文件是否完整。");

            Log.Info(Loc.F("全量恢复完成：{0}，恢复 {1} 个文件，失败 {2}", instance.Name, summary.Total, summary.Failed));

            return new UninstallOutcome(true, false, false, 0, 0, summary.Total, summary.Failed, 0,
                Loc.F("卸载完成，实例已恢复为原版游戏状态。\n目标实例：{0}\n恢复文件数：{1}", instance.Name, summary.Total) +
                (summary.Failed > 0 ? Loc.F("\n（其中 {0} 个文件复制失败）", summary.Failed) : string.Empty) + warning);
        }
        catch
        {
            journal.Rollback();
            throw;
        }
    }

    // ————— 地图包（单 .map 文件）卸载 —————

    private static UninstallOutcome UninstallMap(GameInstance instance, string packageName,
        IProgress<ProgressSample>? progress, CancellationToken token)
    {
        var gameRoot = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var mapsCustom = Path.Combine(gameRoot, "Maps", "Custom");
        var journal = new OperationJournal(Paths.ScratchFor(instance.EffectiveGameDir));

        var candidates = new List<string>();
        var record = FindRecord(instance, PackageType.Map, packageName);

        if (record is { Files.Count: > 0 })
        {
            foreach (var relative in record.Files) AddMapCandidate(candidates, gameRoot, mapsCustom, relative);
        }
        else
        {
            // 没有精确记录：按包名猜 .map / .yrm / .mpr
            var stem = Path.GetFileNameWithoutExtension(packageName);

            foreach (var extension in new[] { ".map", ".yrm", ".mpr" })
            {
                AddMapCandidate(candidates, gameRoot, mapsCustom, Path.Combine("Maps", "Custom", stem + extension));
                AddMapCandidate(candidates, gameRoot, mapsCustom, Path.Combine("Maps", "Custom", packageName + extension));
            }
        }

        var deleted = 0;
        var failed = 0;

        try
        {
            foreach (var file in candidates)
            {
                token.ThrowIfCancellationRequested();

                if (!File.Exists(file)) continue;

                if (journal.MoveToQuarantine(file) is null) failed++;
                else
                {
                    deleted++;
                    Log.Info(Loc.F("已删除地图文件：{0}", file));
                }
            }

            RemoveInstalledNames(instance, PackageType.Map, packageName);
            InstallRecordStore.Delete(instance, PackageType.Map, packageName);

            journal.Commit();
            progress?.Report(new ProgressSample(1));

            var message = deleted == 0
                ? Loc.F("在 Maps\\Custom 中未找到与「{0}」匹配的文件，可能已被手动删除，仅清除了安装记录。", packageName)
                : Loc.F("已删除 {0} 个地图文件", deleted) + (failed > 0 ? Loc.F("（{0} 个失败）", failed) : string.Empty);

            return new UninstallOutcome(failed == 0, false, false, deleted, failed, 0, 0, 0, message);
        }
        catch
        {
            journal.Rollback();
            throw;
        }
    }

    // ————— 工具 —————

    /// <summary>
    /// 把相对路径按「相对游戏目录」解析；旧版地图记录是相对 <c>Maps\Custom</c> 的，两种都认。
    /// </summary>
    private static void AddMapCandidate(List<string> candidates, string gameRoot, string mapsCustom, string relative)
    {
        var normalized = PathGuard.NormalizeRelative(relative);
        if (normalized.Length == 0) return;

        if (PathGuard.TryResolve(gameRoot, normalized, out var fromGameRoot) &&
            File.Exists(fromGameRoot) &&
            !candidates.Contains(fromGameRoot, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(fromGameRoot);
            return;
        }

        var prefix = "Maps/Custom/";
        var nested = normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? normalized[prefix.Length..]
            : normalized;

        if (!PathGuard.TryResolve(mapsCustom, nested, out var fromMapsCustom)) return;
        if (!File.Exists(fromMapsCustom)) return;
        if (candidates.Contains(fromMapsCustom, StringComparer.OrdinalIgnoreCase)) return;

        candidates.Add(fromMapsCustom);
    }

    private static InstallRecord? FindRecord(GameInstance instance, PackageType type, string packageName)
    {
        foreach (var name in InstallRecordStore.CandidateNames(packageName))
        {
            var record = InstallRecordStore.Load(instance, type, name);
            if (record is not null) return record;
        }

        return null;
    }

    /// <summary>包名统一用「去掉压缩包扩展名」的形式记录（旧版 16878 行）。</summary>
    private static string RecordNameOf(string packageName, bool isArchive)
        => isArchive ? Path.GetFileNameWithoutExtension(packageName) : packageName;

    private static void RemoveInstalledNames(GameInstance instance, PackageType type, string packageName)
    {
        foreach (var name in InstallRecordStore.CandidateNames(packageName)) instance.RemoveInstalled(type, name);

        InstanceStore.Save(instance);
    }

    /// <summary>是否需要「先把整个目标目录移走再铺新内容」。</summary>
    private static bool ShouldReplaceWholeDirectory(PackageTarget target, CopyConflictPolicy policy)
        => policy == CopyConflictPolicy.Overwrite
           && !target.MergeIntoRoot
           && Directory.Exists(target.SourcePath)
           && Directory.Exists(target.TargetDirectory);

    /// <summary>算出本次会落到游戏目录的文件（相对游戏目录，"/" 分隔）。</summary>
    private static List<string> ResolveTargetFiles(string gameDirectory, string contentRoot,
        string targetDirectory, string packageName)
    {
        var result = new List<string>();
        var gameRoot = PathGuard.NormalizeRoot(gameDirectory);

        if (File.Exists(contentRoot))
        {
            var fileName = Path.GetFileName(contentRoot);
            if (fileName.Length == 0) fileName = packageName;

            result.Add(PathGuard.RelativeOf(gameRoot, Path.Combine(targetDirectory, fileName)));
            return result;
        }

        foreach (var relative in DirectoryCopier.ListFiles(contentRoot))
        {
            var target = Path.Combine(targetDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            result.Add(PathGuard.RelativeOf(gameRoot, target));
        }

        return result;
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

    private static InstallOutcome Fail(string message)
    {
        Log.Warn(Loc.F("安装失败：{0}", message));
        return new InstallOutcome(false, false, false, 0, 0, 0, message);
    }

    private static UninstallOutcome FailUninstall(string message)
    {
        Log.Warn(Loc.F("卸载失败：{0}", message));
        return new UninstallOutcome(false, false, false, 0, 0, 0, 0, 0, message);
    }
}
