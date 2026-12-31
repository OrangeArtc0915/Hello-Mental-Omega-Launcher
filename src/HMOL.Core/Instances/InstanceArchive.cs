using System.IO;
using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.App;
using HMOL.Core.Backup;
using HMOL.Core.Games;
using HMOL.Core.IO;
using HMOL.Core.Logging;
using HMOL.Core.Packages;
using HMOL.Core.Localization;

namespace HMOL.Core.Instances;

/// <summary>
/// 实例导出包里的 <c>instance_info.json</c>。
/// 键名沿用旧版（snake_case），这样旧版导出的实例包也能直接导入。
/// </summary>
public sealed class InstanceArchiveInfo
{
    [JsonPropertyName("format")] public string Format { get; set; } = InstanceArchive.FormatName;

    [JsonPropertyName("format_version")] public int FormatVersion { get; set; } = 1;

    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;

    [JsonPropertyName("original_path")] public string OriginalPath { get; set; } = string.Empty;

    [JsonPropertyName("export_date")] public DateTime ExportDate { get; set; } = DateTime.Now;

    [JsonPropertyName("created_time")] public DateTime CreatedAt { get; set; } = DateTime.Now;

    [JsonPropertyName("instance_id")] public string InstanceId { get; set; } = string.Empty;

    [JsonPropertyName("game_files_count")] public int GameFilesCount { get; set; }

    [JsonPropertyName("total_size_bytes")] public long TotalSizeBytes { get; set; }

    /// <summary>导出时该实例已安装的包。旧版有七类键，读取时会并入 plugin。</summary>
    [JsonPropertyName("installed_packages")] public Dictionary<string, List<string>> InstalledPackages { get; set; } = [];

    /// <summary>游戏类型。旧版导出的包没有这个键，按心灵终结处理。</summary>
    [JsonPropertyName("game_kind")] public GameKind Kind { get; set; } = GameKind.MentalOmega;

    /// <summary>用户指定的主程序（游戏目录内时是相对路径）。旧版包没有这个键，按自动探测处理。</summary>
    [JsonPropertyName("executable")] public string Executable { get; set; } = string.Empty;

    /// <summary>多版本列表（旧归档里没有这个字段时为空）。</summary>
    [JsonPropertyName("versions")] public List<InstanceVersion>? Versions { get; set; }

    /// <summary>实例备注（旧归档没有这个字段时为空）。</summary>
    [JsonPropertyName("note")] public string Note { get; set; } = string.Empty;

    /// <summary>实例标签（旧归档没有这个字段时为空）。</summary>
    [JsonPropertyName("tags")] public List<string>? Tags { get; set; }

    /// <summary>是否置顶。</summary>
    [JsonPropertyName("pinned")] public bool Pinned { get; set; }

    [JsonPropertyName("run_as_admin")] public bool RunAsAdmin { get; set; }

    [JsonPropertyName("prefer_high_performance_gpu")] public bool PreferHighPerformanceGpu { get; set; }

    [JsonPropertyName("process_priority")] public string ProcessPriority { get; set; } = "Normal";

    /// <summary>导入后是否恢复版本隔离（开启时用解压出的文件新建一份隔离目录）。</summary>
    [JsonPropertyName("isolation_enabled")] public bool IsolationEnabled { get; set; }

    /// <summary>
    /// 导出者锁定的设置项（见 <see cref="InstanceLockKinds"/>）。导出时可以勾选，
    /// 导入后为硬锁；旧归档没有这个字段时为空（不锁定任何设置）。
    /// </summary>
    [JsonPropertyName("locked_settings")] public List<string>? LockedSettings { get; set; }
}

/// <summary>
/// 实例的导出 / 导入。包结构沿用旧版：根下 <c>instance_info.json</c> + <c>game_files\</c>（游戏目录内容）。
/// 导入时按包里的游戏类型校验 <c>game_files</c> 是有效的游戏目录，并把游戏文件复制到实例数据目录。
/// </summary>
public static class InstanceArchive
{
    public const string FormatName = "hmol-instance";

    public const string InfoFileName = "instance_info.json";

    public const string GameFilesDirectoryName = "game_files";

    /// <summary>读写缓冲（导出打包与导入搬移共用）。</summary>
    private const int CopyBufferSize = 1024 * 1024;

    /// <summary>FileStream 内部缓冲：外部已经有 1MB 缓冲，内部开小一点，避免每个文件都分配两块 1MB。</summary>
    private const int StreamBufferSize = 64 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        // 用户可能手工改过导出信息，键名大小写不敏感
        PropertyNameCaseInsensitive = true,
        // 不转义中文，保证用户手工查看配置时看得懂
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// 导出实例：游戏目录内容整体打包为 HMOL 专有实例包（.HMOLp）。
    /// 外层是带文件头、格式版本与 SHA-256 校验的自定义容器，内部用流式 ZIP 压缩。
    /// 旧版 .zip / .7z 仍可通过 <see cref="Import"/> 导入。
    /// </summary>
    public static InstanceResult Export(GameInstance instance, string exportPath,
        CompressionLevel level = CompressionLevel.Optimal, IProgress<ProgressSample>? progress = null,
        CancellationToken token = default, IReadOnlyCollection<string>? lockedSettings = null)
    {
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        if (string.IsNullOrWhiteSpace(exportPath)) return new InstanceResult(false, Loc.T("导出路径不能为空"));

        if (!Directory.Exists(instance.GameDir))
            return new InstanceResult(false, Loc.F("游戏路径不存在：{0}", instance.GameDir));

        var target = Path.GetFullPath(exportPath);
        var targetDirectory = Path.GetDirectoryName(target);

        if (string.IsNullOrEmpty(targetDirectory) || !Directory.Exists(targetDirectory))
            return new InstanceResult(false, Loc.F("导出目录不存在：{0}", targetDirectory));

        if (File.Exists(target))
            return new InstanceResult(false, Loc.F("目标文件已存在，请先删除或更换名称：{0}", target));

        if (!InstancePackageFormat.HasPackageExtension(target))
        {
            return new InstanceResult(false,
                Loc.F("实例导出只支持 {0} 格式，请使用该扩展名。", InstancePackageFormat.Extension));
        }

        var partial = target + ".partial";

        try
        {
            var files = CollectFiles(instance.GameDir);
            if (files.Count == 0) return new InstanceResult(false, Loc.T("实例中没有文件可导出"));

            var totalSize = files.Sum(file => file.Size);

            var info = new InstanceArchiveInfo
            {
                Name = instance.Name,
                OriginalPath = instance.GameDir,
                CreatedAt = instance.CreatedAt,
                InstanceId = instance.Id,
                GameFilesCount = files.Count,
                TotalSizeBytes = totalSize,
                InstalledPackages = instance.InstalledPackages.ToDictionary(pair => pair.Key, pair => pair.Value.ToList()),
                Kind = instance.Kind,
                Executable = instance.Executable,
                Versions = [.. instance.Versions.Select(item => new InstanceVersion
                {
                    Name = item.Name,
                    Executable = item.Executable
                })],
                Note = instance.Note,
                Tags = instance.Tags.ToList(),
                Pinned = instance.Pinned,
                RunAsAdmin = instance.RunAsAdmin,
                PreferHighPerformanceGpu = instance.PreferHighPerformanceGpu,
                ProcessPriority = instance.ProcessPriority,
                IsolationEnabled = instance.IsolationEnabled,
                // 本次导出显式传入的锁定项优先；未传入时沿用实例原有的锁定项
                LockedSettings = InstanceLockKinds.Normalize(lockedSettings ?? instance.LockedSettings)
            };

            if (File.Exists(partial)) File.Delete(partial);

            var header = new InstancePackageHeader
            {
                Name = instance.Name,
                InstanceId = instance.Id,
                ExportDate = info.ExportDate,
                Payload = "zip",
                Compression = level == CompressionLevel.Fastest ? "fastest" : "optimal",
                GameFilesCount = files.Count,
                TotalSizeBytes = totalSize
            };

            byte[] headerHash;
            long payloadStart;
            long payloadLength;

            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                headerHash = InstancePackageFormat.WriteHeader(stream, header);
                payloadStart = stream.Position;

                using var zipStream = new InstancePackageFormat.OffsetWriteStream(stream, payloadStart);
                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var infoEntry = archive.CreateEntry(InfoFileName, CompressionLevel.Optimal);
                    using (var entryStream = infoEntry.Open())
                    using (var writer = new StreamWriter(entryStream, System.Text.Encoding.UTF8))
                    {
                        writer.Write(JsonSerializer.Serialize(info, Options));
                    }

                    var finished = 0;
                    var doneBytes = 0L;
                    var lastReported = -1.0;
                    var buffer = new byte[CopyBufferSize];

                    // 按字节报进度：几个 GB 的实例里单个大文件很多，按文件报会让进度条长时间不动
                    void Report()
                    {
                        if (progress is null) return;

                        var value = totalSize > 0
                            ? Math.Min(1, (double)doneBytes / totalSize)
                            : (double)finished / files.Count;

                        if (value - lastReported < 0.005) return;

                        lastReported = value;
                        progress.Report(new ProgressSample(value, doneBytes, totalSize));
                    }

                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();

                        var entry = archive.CreateEntry($"{GameFilesDirectoryName}/{file.Relative}", level);

                        try
                        {
                            using var source = new FileStream(file.Full, FileMode.Open, FileAccess.Read, FileShare.Read,
                                StreamBufferSize, FileOptions.SequentialScan);
                            using var destination = entry.Open();

                            int read;
                            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                token.ThrowIfCancellationRequested();

                                destination.Write(buffer, 0, read);
                                doneBytes += read;
                                Report();
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // 单个文件读不了就跳过，尽量把能导的都导出去（与旧版一致）
                            Log.Warn(Loc.F("导出时跳过无法读取的文件：{0}（{1}）", file.Full, ex.Message));
                            continue;
                        }

                        finished++;
                        Report();
                    }
                }

                payloadLength = stream.Position - payloadStart;
                stream.Flush();
            }

            // ZIP 写入过程中会回填本地文件头，顺序写入哈希不可靠；这里对最终 payload 回读计算一次 SHA-256
            var payloadHash = InstancePackageFormat.ComputeHash(partial, payloadStart, payloadLength, token);
            using (var stream = new FileStream(partial, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.Position = stream.Length;
                InstancePackageFormat.WriteFooter(stream, payloadLength, payloadHash, headerHash);
                stream.Flush();
            }

            File.Move(partial, target, overwrite: false);
            progress?.Report(new ProgressSample(1));

            var sizeText = BackupService.FormatSize(new FileInfo(target).Length);

            var lockNote = info.LockedSettings.Count == 0
                ? string.Empty
                : Loc.F("\n\n已锁定设置：{0}（导入后无法关闭）", InstanceLockKinds.Describe(info.LockedSettings));

            return new InstanceResult(true,
                Loc.F("实例「{0}」已导出到：\n{1}\n\n", instance.Name, target) +
                Loc.F("源文件：{0} 个（{1}）\n实例包：{2}", files.Count, BackupService.FormatSize(totalSize), sizeText) +
                lockNote);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partial);
            return new InstanceResult(false, Loc.T("导出已取消"));
        }
        catch (Exception ex)
        {
            TryDeleteFile(partial);
            Log.Error(Loc.F("导出实例失败：{0}", instance.Name), ex);
            return new InstanceResult(false, Loc.F("导出失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 导入实例（对应旧版 import_instance）：解压 → 校验 → 复制游戏文件到实例数据目录 → 建立实例。
    /// 返回新建实例的 Id（失败时为 null）。支持新的 .HMOLp 专有实例包，并兼容旧版 .zip / .7z / .rar 实例包。
    /// </summary>
    public static (InstanceResult Result, string? InstanceId) Import(string archivePath,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return (new InstanceResult(false, Loc.T("文件不存在")), null);

        var isHmolp = InstancePackageFormat.HasPackageExtension(archivePath)
                      || InstancePackageFormat.IsPackageFile(archivePath);
        if (!isHmolp && !ArchiveFormats.IsSupported(archivePath))
            return (new InstanceResult(false,
                Loc.F("只支持 {0} 或旧版 {1} 格式的实例包，当前文件是 {2}",
                    InstancePackageFormat.Extension, ArchiveFormats.Display, Path.GetFileName(archivePath))), null);

        // id 先定下来：暂存目录要落在「实例目录所在分区」上。同盘才有机会直接改名搬过去，
        // 否则 GB 级内容得先写到系统盘再复制过来，既慢又容易把系统盘写满。
        var id = GameInstance.NewId();
        var instanceDirectory = Paths.InstanceDir(id);
        var scratch = Paths.ScratchFor(instanceDirectory);
        var tempDirectory = Path.Combine(scratch, $"import_{DateTime.Now:yyyyMMdd_HHmmss_fff}");

        try
        {
            Directory.CreateDirectory(tempDirectory);

            if (isHmolp)
            {
                using var package = InstancePackageFormat.Open(archivePath, out var containerError);
                if (package is null)
                    return (new InstanceResult(false, Loc.F("实例包格式无效：{0}", containerError ?? Loc.T("无法读取"))), null);

                if (!InstancePackageFormat.VerifyPayload(package, token))
                    return (new InstanceResult(false, Loc.T("实例包校验失败：文件可能已损坏")), null);

                if (!ArchiveExtractor.TryExtractZipStream(package.Payload, tempDirectory, Path.GetFileName(archivePath),
                        out var zipError, progress is null ? null : new ProgressSpan(progress, 0.05, 0.3), token))
                {
                    return (new InstanceResult(false, Loc.F("导入失败：{0}", zipError)), null);
                }
            }
            else if (!ArchiveExtractor.TryExtract(archivePath, tempDirectory, out var error,
                         progress is null ? null : new ProgressSpan(progress, 0.05, 0.3), token))
            {
                return (new InstanceResult(false, Loc.F("导入失败：{0}", error)), null);
            }

            var infoPath = Path.Combine(tempDirectory, InfoFileName);
            if (!File.Exists(infoPath))
                return (new InstanceResult(false, Loc.T("无效的实例文件：缺少配置文件")), null);

            var info = JsonSerializer.Deserialize<InstanceArchiveInfo>(File.ReadAllText(infoPath), Options);
            if (info is null) return (new InstanceResult(false, Loc.T("配置文件格式错误")), null);

            var gameFiles = Path.Combine(tempDirectory, GameFilesDirectoryName);
            if (!Directory.Exists(gameFiles))
                return (new InstanceResult(false, Loc.T("无法找到游戏文件目录（game_files）")), null);

            if (!GameLocator.IsGameDirectory(gameFiles, info.Kind, info.Executable))
                return (new InstanceResult(false, Loc.T("解压出来的文件不是有效的游戏目录")), null);

            var name = ResolveName(string.IsNullOrWhiteSpace(info.Name) ? Loc.T("导入的实例") : info.Name);

            var summary = MoveIntoPlace(gameFiles, instanceDirectory, progress, token);

            if (summary.Total == 0 || summary.AllFailed)
            {
                TryDeleteDirectory(instanceDirectory);
                return (new InstanceResult(false, summary.Total == 0
                    ? Loc.T("游戏文件为空，导入失败")
                    : Loc.F("复制游戏文件失败：所有 {0} 个文件均无法复制", summary.Total)), null);
            }

            if (token.IsCancellationRequested)
            {
                TryDeleteDirectory(instanceDirectory);
                return (new InstanceResult(false, Loc.T("导入已取消")), null);
            }

            var instance = new GameInstance
            {
                Id = id,
                Name = name,
                GameDir = instanceDirectory,
                CreatedAt = info.CreatedAt == default ? DateTime.Now : info.CreatedAt,
                Kind = info.Kind,
                // 游戏文件已复制到新实例目录，相对主程序名照旧可用；绝对路径在导入后失效时会退回自动探测
                Executable = info.Executable,
                // 多版本列表跟着一起搬（旧归档没有这个字段，导入后就是空列表）
                Versions = [.. (info.Versions ?? []).Select(item => new InstanceVersion
                {
                    Name = item.Name,
                    Executable = item.Executable
                })],
                // 启动器侧的配置跟着一起还原（旧归档没有这些字段时保持默认值）
                Note = (info.Note ?? string.Empty).Trim(),
                Tags = info.Tags ?? [],
                Pinned = info.Pinned,
                RunAsAdmin = info.RunAsAdmin,
                PreferHighPerformanceGpu = info.PreferHighPerformanceGpu,
                ProcessPriority = Launch.LaunchOptionsService.NormalizePriority(info.ProcessPriority),
                LockedSettings = InstanceLockKinds.Normalize(info.LockedSettings)
            };

            instance.InstalledPackages = info.InstalledPackages;
            instance.MigrateLegacyPackages();

            var isolationNote = string.Empty;
            if (info.IsolationEnabled)
            {
                instance.IsolationEnabled = true;

                if (!IsolationService.EnsureProfile(instance, out var isolationError))
                {
                    instance.IsolationEnabled = false;
                    isolationNote = Loc.F("\n版本隔离开启失败，已按未隔离导入：{0}", isolationError);
                    Log.Warn(Loc.F("导入实例时创建隔离目录失败：{0}（{1}）", name, isolationError));
                }
            }

            InstanceManager.EnsureDirectories(instance);
            InstanceStore.Upsert(instance);
            progress?.Report(new ProgressSample(1));

            Log.Info(Loc.F("实例「{0}」导入成功，共 {1} 个文件 → {2}", name, summary.Total, instanceDirectory));

            var lockNote = instance.LockedSettings.Count == 0
                ? string.Empty
                : Loc.F("\n该实例已锁定设置：{0}（无法在本机关闭）", InstanceLockKinds.Describe(instance.LockedSettings));
            if (instance.LockedSettings.Count > 0)
                Log.Info(Loc.F("导入的实例「{0}」带有锁定设置：{1}", name, string.Join(",", instance.LockedSettings)));

            return (new InstanceResult(true,
                Loc.F("实例「{0}」导入成功", name) +
                (summary.Failed > 0 ? Loc.F("\n（其中 {0} 个文件复制失败）", summary.Failed) : string.Empty) +
                isolationNote + lockNote), id);
        }
        catch (OperationCanceledException)
        {
            return (new InstanceResult(false, Loc.T("导入已取消")), null);
        }
        catch (JsonException)
        {
            return (new InstanceResult(false, Loc.T("配置文件格式错误")), null);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入实例失败：{0}", archivePath), ex);
            return (new InstanceResult(false, Loc.F("导入失败：{0}", ex.Message)), null);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
            Paths.CleanupScratch(scratch);
        }
    }

    /// <summary>
    /// 把解压出来的游戏文件搬进实例目录。暂存目录与实例目录同分区时直接
    /// <see cref="Directory.Move"/>（改名，瞬间完成）；跨分区才退化为带进度的复制。
    /// </summary>
    private static CopySummary MoveIntoPlace(string source, string target, IProgress<ProgressSample>? progress,
        CancellationToken token)
    {
        if (PathGuard.SameVolume(source, target) && !Directory.Exists(target))
        {
            try
            {
                Directory.Move(source, target);
                progress?.Report(new ProgressSample(1));

                return new CopySummary(DirectoryCopier.CountFiles(target), 0, 0,
                    DirectoryCopier.GetSize(target), []);
            }
            catch (IOException ex)
            {
                // 目标卷不支持目录改名等情况：退回逐文件复制
                Log.Warn(Loc.F("同分区搬移失败，退回复制：{0} → {1}（{2}）", source, target, ex.Message));
            }
        }

        Directory.CreateDirectory(target);

        return DirectoryCopier.Copy(source, target, CopyConflictPolicy.Overwrite, null,
            progress is null ? null : new ProgressSpan(progress, 0.3, 0.9), token, consumeSource: true);
    }

    /// <summary>枚举游戏目录下的文件（缓存大小，避免后续多次 stat）。</summary>
    private static List<(string Full, string Relative, long Size)> CollectFiles(string directory)
    {
        var result = new List<(string, string, long)>();
        var root = Path.GetFullPath(directory);

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                result.Add((file, Path.GetRelativePath(root, file).Replace('\\', '/'), new FileInfo(file).Length));
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("跳过无法读取的文件：{0}（{1}）", file, ex.Message));
            }
        }

        return result;
    }

    /// <summary>同名实例改名为「原名 (n)」（对应旧版 _handle_name_collision）。</summary>
    private static string ResolveName(string originalName)
    {
        var name = originalName;
        var counter = 1;

        while (InstanceStore.All.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            name = $"{originalName} ({counter++})";

            if (counter <= 100) continue;

            name = $"{originalName}_{DateTime.Now:yyyyMMdd_HHmmss}";
            break;
        }

        return name;
    }

    private static void TryDeleteFile(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("清理文件失败：{0}（{1}）", file, ex.Message));
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("清理目录失败：{0}（{1}）", directory, ex.Message));
        }
    }
}
