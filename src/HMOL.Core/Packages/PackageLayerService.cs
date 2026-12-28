using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.App;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.Core.Packages;

/// <summary>包层清单里的一个文件：包把它装到游戏目录后留下的内容指纹。</summary>
public sealed class PackageLayerFile
{
    /// <summary>相对实际游戏目录（隔离目录）的路径，统一用 "/" 分隔。</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>安装后的 SHA-256；只在实际需要校验或对象库还原时计算，旧记录迁移层可为空。</summary>
    public string Sha256 { get; set; } = string.Empty;

    public long Size { get; set; }

    /// <summary>安装后的最后写入时间（UTC Ticks）。用来快速判断文件是否仍是这一层写入的内容，避免每次切换都算哈希。</summary>
    public long LastWriteTimeUtcTicks { get; set; }
}

/// <summary>
/// 隔离实例里的一个包层。启用表示这个包的文件当前应出现在隔离目录里；
/// 禁用表示这些文件已被还原成原版或其它已启用包的版本。
/// </summary>
public sealed class PackageLayer
{
    public string PackageType { get; set; } = string.Empty;

    public string PackageName { get; set; } = string.Empty;

    /// <summary>包目录里的源文件名（压缩包带扩展名）；找不到源文件时无法重新启用。</summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>安装顺序，越大越晚安装；多个启用的包改了同一文件时由顺序靠后的包生效。</summary>
    public long Sequence { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTime InstalledAt { get; set; } = DateTime.Now;

    public List<PackageLayerFile> Files { get; set; } = [];

    public void Normalize()
    {
        var files = new List<PackageLayerFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Files)
        {
            var relative = PathGuard.NormalizeRelative(file.Path);
            if (relative.Length == 0 || !seen.Add(relative)) continue;

            files.Add(new PackageLayerFile
            {
                Path = relative,
                Sha256 = (file.Sha256 ?? string.Empty).Trim().ToLowerInvariant(),
                Size = file.Size,
                LastWriteTimeUtcTicks = file.LastWriteTimeUtcTicks
            });
        }

        Files = files;
    }
}

/// <summary>一个包层相对原始游戏目录改了什么：新增（原版没有）或修改（原版已有）。</summary>
public sealed record LayerChange(string Path, bool IsNew);

/// <summary>启用 / 禁用 / 卸载包层的结果。</summary>
public sealed record LayerToggleOutcome(bool Success, bool Cancelled, string Message, int ChangedFiles);

/// <summary>一个被多个已启用包层同时改动的文件：列表按优先级从高到低排，第一个是当前生效的包。</summary>
public sealed record LayerConflict(string Path, IReadOnlyList<PackageLayer> Layers, PackageLayer Winner);

/// <summary>
/// 隔离实例的包层管理。把隔离目录看成「原版游戏 + 已启用包层」的组合：
/// 每个包安装时记下它改动的文件，启用时应用自己的文件，禁用时把文件还原成原版
/// 或其它已启用包的版本。包内容本身依赖包管理器里的源文件，不重复复制；
/// 被覆盖前的文件放入实例独立的对象库（按 SHA-256 去重）供快速还原。
/// </summary>
public static class PackageLayerService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// 超过这个大小的文件不复制进对象库：大文件直接按原版/包源还原更省时间与空间，
    /// 否则安装一次大包会额外完整复制并哈希一遍被覆盖的巨型文件。
    /// </summary>
    private const long MaxCachedObjectBytes = 64L * 1024 * 1024;

    /// <summary>文件哈希缓存：路径 → (大小, 修改时间, SHA-256)。同一文件元数据没变时不再重复读取。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, long Ticks, string Hash)>
        HashCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>实例的包层清单根目录：<c>instances\&lt;id&gt;\layers</c>。</summary>
    public static string LayersRoot(GameInstance instance) => Path.Combine(instance.InstanceDirectory, "layers");

    /// <summary>实例独立的对象库根目录：<c>instances\&lt;id&gt;\objects</c>。</summary>
    public static string ObjectsRoot(GameInstance instance) => Path.Combine(instance.InstanceDirectory, "objects");

    /// <summary>把包内容写入对象库（按内容哈希去重），供之后还原使用。</summary>
    public static void PutObject(GameInstance instance, string sourceFile, out string hash)
    {
        hash = string.Empty;
        if (instance is null || string.IsNullOrWhiteSpace(sourceFile) || !File.Exists(sourceFile)) return;

        try
        {
            var info = new FileInfo(sourceFile);
            if (info.Length > MaxCachedObjectBytes) return;

            hash = Sha256OfFile(sourceFile);
            if (hash.Length == 0) return;

            var target = ObjectPath(instance, hash);
            if (File.Exists(target)) return;

            Directory.CreateDirectory(ObjectsRoot(instance));
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                DirectoryCopier.CopyFile(sourceFile, temp);
                File.Move(temp, target, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("写入对象库失败：{0}（{1}）", sourceFile, ex.Message));
        }
    }

    /// <summary>安装前把会被覆盖的文件放进对象库，保留一份可还原的旧内容。</summary>
    public static void CapturePreImages(GameInstance instance, IEnumerable<string> relativeFiles)
    {
        if (instance is null || !instance.IsolationEnabled) return;

        var root = instance.EffectiveGameDir;
        if (!Directory.Exists(root)) return;

        var layers = LoadAll(instance);
        var dirty = new HashSet<PackageLayer>();

        foreach (var raw in relativeFiles)
        {
            var relative = PathGuard.NormalizeRelative(raw);
            if (relative.Length == 0) continue;
            if (!PathGuard.TryResolve(root, relative, out var full)) continue;
            if (!File.Exists(full)) continue;

            FileInfo info;
            try { info = new FileInfo(full); }
            catch { continue; }

            if (info.Length > MaxCachedObjectBytes) continue;

            PutObject(instance, full, out var hash);
            if (hash.Length == 0) continue;

            // 如果当前内容来自某个已启用包层（元数据吻合），顺手把哈希补进它的清单，
            // 以后多层叠加时可以直接从对象库还原，不必重新解包。
            var owner = layers
                .Where(layer => layer.Enabled)
                .OrderByDescending(layer => layer.Sequence)
                .FirstOrDefault(layer => FindFile(layer, relative) is not null);

            if (owner is null) continue;

            var ownerFile = FindFile(owner, relative)!;
            if (ownerFile.Sha256.Length > 0) continue;

            if (ownerFile.LastWriteTimeUtcTicks > 0 &&
                ownerFile.Size == info.Length &&
                ownerFile.LastWriteTimeUtcTicks == info.LastWriteTimeUtc.Ticks)
            {
                ownerFile.Sha256 = hash;
                dirty.Add(owner);
            }
        }

        foreach (var layer in dirty)
        {
            try { SaveLayer(instance, layer); }
            catch (Exception ex) { Log.Warn(Loc.F("回写包层哈希失败：{0}（{1}）", layer.PackageName, ex.Message)); }
        }
    }

    /// <summary>确保旧安装记录已迁移为包层（只在隔离实例上生效）。</summary>
    public static void EnsureInitialized(GameInstance instance)
    {
        if (instance is null || !instance.IsolationEnabled) return;
        if (!Directory.Exists(instance.EffectiveGameDir)) return;

        try
        {
            var existing = LoadAll(instance);
            var records = InstallRecordStore.List(instance);

            // 安装记录和已安装列表里都不存在的包层是残留（例如旧版回退或外部清理后），清掉避免干扰选择生效包
            var validKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var record in records)
            {
                var type = PackageTypes.ParseOrNull(record.PackageType);
                if (type is null) continue;

                var directoryName = PackageTypes.DirectoryNameOf(type.Value);
                foreach (var candidate in InstallRecordStore.CandidateNames(record.PackageName))
                    validKeys.Add(KeyOf(directoryName, candidate));
            }

            foreach (var type in PackageTypes.All)
            {
                var directoryName = PackageTypes.DirectoryNameOf(type);
                foreach (var name in instance.InstalledOf(type))
                {
                    foreach (var candidate in InstallRecordStore.CandidateNames(name))
                        validKeys.Add(KeyOf(directoryName, candidate));
                }
            }

            foreach (var layer in existing.ToList())
            {
                if (validKeys.Contains(KeyOf(layer.PackageType, layer.PackageName))) continue;

                var layerType = PackageTypes.ParseOrNull(layer.PackageType);
                if (layerType is not null) DeleteLayer(instance, layerType.Value, layer.PackageName);
                existing.Remove(layer);
            }

            var keys = existing.Select(layer => KeyOf(layer.PackageType, layer.PackageName))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var nextSequence = existing.Count == 0 ? 1 : existing.Max(layer => layer.Sequence) + 1;
            var ordered = records
                .OrderBy(record => record.InstallTime)
                .ThenBy(record => record.PackageType, StringComparer.OrdinalIgnoreCase)
                .ThenBy(record => record.PackageName, StringComparer.OrdinalIgnoreCase);

            foreach (var record in ordered)
            {
                var type = PackageTypes.ParseOrNull(record.PackageType);
                if (type is null) continue;

                var recordName = record.PackageName.Trim();
                if (recordName.Length == 0) continue;

                var key = KeyOf(PackageTypes.DirectoryNameOf(type.Value), recordName);
                if (keys.Contains(key)) continue;

                var layer = BuildMigratedLayer(instance, type.Value, record, nextSequence++);
                SaveLayer(instance, layer);
                keys.Add(key);
                existing.Add(layer);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("初始化包层记录失败：{0}", ex.Message));
        }
    }

    /// <summary>列出隔离实例的包层；不传类型时列出全部。</summary>
    public static IReadOnlyList<PackageLayer> List(GameInstance instance, PackageType? type = null)
    {
        if (instance is null || !instance.IsolationEnabled) return [];

        EnsureInitialized(instance);

        var layers = LoadAll(instance);
        if (type is not null)
        {
            var directoryName = PackageTypes.DirectoryNameOf(type.Value);
            layers = layers.Where(layer =>
                string.Equals(layer.PackageType, directoryName, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return layers.OrderBy(layer => layer.Sequence).ToList();
    }

    /// <summary>按包名查找包层；找不到返回 null。</summary>
    public static PackageLayer? FindLayer(GameInstance instance, PackageType type, string packageName)
    {
        if (instance is null || !instance.IsolationEnabled) return null;

        EnsureInitialized(instance);

        foreach (var candidate in InstallRecordStore.CandidateNames(packageName))
        {
            var layer = ReadLayer(instance, type, candidate);
            if (layer is not null) return layer;
        }

        var directoryName = PackageTypes.DirectoryNameOf(type);
        return LoadAll(instance).FirstOrDefault(layer =>
            string.Equals(layer.PackageType, directoryName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(layer.PackageName, packageName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>列出包相对原始游戏目录改动的文件：原版不存在的标为新增，其余标为修改。</summary>
    public static IReadOnlyList<LayerChange> ListChanges(GameInstance instance, PackageLayer layer)
    {
        var result = new List<LayerChange>();

        if (instance is null || layer is null) return result;

        var baseRoot = PathGuard.NormalizeRoot(instance.GameDir);

        foreach (var file in layer.Files)
        {
            var relative = PathGuard.NormalizeRelative(file.Path);
            if (relative.Length == 0) continue;

            var existsInBase = PathGuard.TryResolve(baseRoot, relative, out var baseFull) && File.Exists(baseFull);
            result.Add(new LayerChange(relative, !existsInBase));
        }

        return result.OrderBy(change => change.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>启用或禁用一个包层，并把隔离目录里受影响的文件同步成「原版 + 已启用包层」的状态。</summary>
    public static LayerToggleOutcome SetEnabled(GameInstance instance, PackageType type, string packageName, bool enabled,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        OperationJournal? journal = null;
        var scratch = string.Empty;
        var sessions = new List<PackageSourceMap>();

        try
        {
            if (instance is null) return FailToggle(Loc.T("未指定实例"));
            if (!instance.IsolationEnabled) return FailToggle(Loc.T("只有开启版本隔离的实例才能使用包层启用/禁用。"));
            if (!Directory.Exists(instance.EffectiveGameDir))
                return FailToggle(Loc.F("当前实例的游戏目录已不存在或被移动：{0}", instance.EffectiveGameDir));

            EnsureInitialized(instance);

            var layer = FindLayer(instance, type, packageName);
            if (layer is null) return FailToggle(Loc.T("未找到这个包的包层记录，请重新安装该包后再试。"));

            if (layer.Enabled == enabled)
            {
                return new LayerToggleOutcome(true, false,
                    enabled
                        ? Loc.F("包「{0}」已经是启用状态。", layer.PackageName)
                        : Loc.F("包「{0}」已经是禁用状态。", layer.PackageName), 0);
            }

            if (layer.Files.Count == 0)
                return FailToggle(Loc.T("这个包的包层里没有记录任何文件，无法切换状态。"));

            if (enabled)
            {
                // 包层内容依赖包管理器里的源文件：源文件被删后不能重新启用（即使对象库缓存过旧内容）
                var layerType = PackageTypes.ParseOrNull(layer.PackageType) ?? type;
                var sourceEntry = PackageLibrary.FindByRecordName(layerType, layer.SourceName)
                                  ?? PackageLibrary.FindByRecordName(layerType, layer.PackageName);

                if (sourceEntry is null)
                    return FailToggle(Loc.F("无法重新读取包「{0}」的源文件：{1}", layer.PackageName,
                        Loc.T("包目录里找不到这个包的源文件，请重新导入该包后再试。")));
            }

            var allLayers = LoadAll(instance);
            var dirtyLayers = new HashSet<PackageLayer>();
            var affected = layer.Files
                .Select(file => PathGuard.NormalizeRelative(file.Path))
                .Where(path => path.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var baseRoot = PathGuard.NormalizeRoot(instance.GameDir);
            var effectiveRoot = PathGuard.NormalizeRoot(instance.EffectiveGameDir);

            // 先算出每个受影响文件在切换后应该是什么内容；需要重新读取其它包源的先打开源
            var plans = new List<EditPlan>();

            foreach (var relative in affected)
            {
                token.ThrowIfCancellationRequested();

                var winner = allLayers
                    .Where(candidate => (SameLayer(candidate, layer) ? enabled : candidate.Enabled))
                    .Where(candidate => FindFile(candidate, relative) is not null)
                    .OrderByDescending(candidate => candidate.Sequence)
                    .FirstOrDefault();

                if (!PathGuard.TryResolve(effectiveRoot, relative, out var destination))
                    throw new IOException(Loc.F("包层里的文件路径不合法：{0}", relative));

                var currentExists = File.Exists(destination);

                if (winner is null)
                {
                    var baseExists = PathGuard.TryResolve(baseRoot, relative, out var baseFull) && File.Exists(baseFull);

                    if (!baseExists)
                    {
                        if (currentExists) plans.Add(new EditPlan(EditKind.Delete, relative, string.Empty, string.Empty, null, null));
                        continue;
                    }

                    if (currentExists && FileContentEquals(baseFull, destination)) continue;

                    plans.Add(new EditPlan(EditKind.Copy, relative, baseFull, string.Empty, null, null));
                    continue;
                }

                var winnerFile = FindFile(winner, relative)!;

                // 先比大小 + 修改时间（零读取），相同时直接认为就是该包的内容；不一致再退回哈希校验
                if (currentExists && MatchesContent(winnerFile, destination)) continue;

                var expected = (winnerFile.Sha256 ?? string.Empty).Trim();

                // 对象库里如果已经有这份内容（之前被别的包覆盖前存过），直接取用，省去重新解包
                var source = string.Empty;
                if (expected.Length > 0)
                {
                    var cached = ObjectPath(instance, expected);
                    if (File.Exists(cached)) source = cached;
                }

                if (source.Length == 0)
                {
                    var session = sessions.FirstOrDefault(item => SameLayer(item.Layer, winner));
                    if (session is null)
                    {
                        session = OpenSourceMap(instance, winner, out var error);
                        if (session is null)
                        {
                            return FailToggle(Loc.F("无法重新读取包「{0}」的源文件：{1}", winner.PackageName, error));
                        }

                        sessions.Add(session);
                    }

                    if (!session.TryGetSource(relative, out source))
                    {
                        return FailToggle(Loc.F("包「{0}」的源文件里找不到文件：{1}", winner.PackageName, relative));
                    }
                }

                plans.Add(new EditPlan(EditKind.Copy, relative, source, expected, winner, winnerFile));
            }

            if (plans.Count == 0)
            {
                layer.Enabled = enabled;
                SaveLayer(instance, layer);

                return new LayerToggleOutcome(true, false,
                    enabled
                        ? Loc.F("已启用包「{0}」。", layer.PackageName)
                        : Loc.F("已禁用包「{0}」。", layer.PackageName), 0);
            }

            scratch = Paths.ScratchFor(instance.EffectiveGameDir);
            journal = new OperationJournal(scratch);

            var deletedPaths = new List<string>();
            var changed = 0;

            foreach (var plan in plans)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new ProgressSample((double)changed / plans.Count));

                if (!PathGuard.TryResolve(effectiveRoot, plan.RelativePath, out var destination))
                    throw new IOException(Loc.F("包层里的文件路径不合法：{0}", plan.RelativePath));

                if (File.Exists(destination) && journal.MoveToQuarantine(destination) is null)
                    throw new IOException(Loc.F("无法移走现有文件：{0}", destination));

                if (plan.Kind == EditKind.Delete)
                {
                    deletedPaths.Add(plan.RelativePath);
                    changed++;
                    continue;
                }

                var directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                journal.TrackCreated(destination);
                InvalidateHash(destination);
                DirectoryCopier.CopyFile(plan.SourcePath, destination);

                if (plan.ExpectedHash.Length > 0)
                {
                    var actual = Sha256OfFile(destination);
                    if (!HashEquals(actual, plan.ExpectedHash))
                        throw new IOException(Loc.F("文件校验失败：{0}", plan.RelativePath));
                }

                if (plan.WinnerFile is not null)
                {
                    var info = new FileInfo(destination);
                    plan.WinnerFile.Size = info.Length;
                    plan.WinnerFile.LastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks;
                    if (plan.ExpectedHash.Length > 0) plan.WinnerFile.Sha256 = plan.ExpectedHash;
                    if (plan.Winner is not null) dirtyLayers.Add(plan.Winner);
                }

                changed++;
            }

            if (token.IsCancellationRequested) throw new OperationCanceledException();

            layer.Enabled = enabled;
            SaveLayer(instance, layer);
            journal.Commit();

            foreach (var dirty in dirtyLayers)
            {
                if (SameLayer(dirty, layer)) continue;
                try { SaveLayer(instance, dirty); }
                catch (Exception ex) { Log.Warn(Loc.F("保存包层文件指纹失败：{0}（{1}）", dirty.PackageName, ex.Message)); }
            }

            if (deletedPaths.Count > 0)
                DirectoryCopier.CleanEmptyDirectories(effectiveRoot, deletedPaths);

            progress?.Report(new ProgressSample(1));

            Log.Info(Loc.F("包层状态已切换：{0}（{1}），{2} 个文件受影响",
                layer.PackageName, enabled ? Loc.T("启用") : Loc.T("禁用"), changed));

            return new LayerToggleOutcome(true, false,
                enabled
                    ? Loc.F("已启用包「{0}」。", layer.PackageName)
                    : Loc.F("已禁用包「{0}」。", layer.PackageName), changed);
        }
        catch (OperationCanceledException)
        {
            journal?.Rollback();
            return new LayerToggleOutcome(false, true, Loc.T("切换包状态已取消，已回滚本次改动"), 0);
        }
        catch (Exception ex)
        {
            journal?.Rollback();
            Log.Error(Loc.F("切换包层状态失败：{0}", packageName), ex);
            return FailToggle(Loc.F("切换包状态失败：{0}", ex.Message));
        }
        finally
        {
            foreach (var session in sessions) session.Dispose();
            Paths.CleanupScratch(scratch);
        }
    }

    /// <summary>
    /// 卸载隔离实例里的一个包：先禁用并还原它改过的文件，再移除包层、安装记录与已安装列表条目。
    /// </summary>
    public static LayerToggleOutcome Uninstall(GameInstance instance, PackageType type, string packageName,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        try
        {
            if (instance is null) return FailToggle(Loc.T("未指定实例"));
            if (!instance.IsolationEnabled) return FailToggle(Loc.T("只有开启版本隔离的实例才能使用包层卸载。"));

            var layer = FindLayer(instance, type, packageName);
            if (layer is null) return FailToggle(Loc.T("未找到这个包的包层记录，无法卸载。"));

            if (layer.Enabled)
            {
                var off = SetEnabled(instance, type, layer.PackageName, false, progress, token);
                if (!off.Success) return off;
            }

            var layerType = PackageTypes.ParseOrNull(layer.PackageType) ?? type;
            DeleteLayer(instance, layerType, layer.PackageName);

            foreach (var candidate in InstallRecordStore.CandidateNames(packageName)
                         .Concat(InstallRecordStore.CandidateNames(layer.PackageName))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                instance.RemoveInstalled(type, candidate);
            }

            InstanceStore.Save(instance);
            InstallRecordStore.Delete(instance, type, packageName);
            InstallRecordStore.Delete(instance, layerType, layer.PackageName);
            PruneObjects(instance);

            Log.Info(Loc.F("已卸载包层：{0}（{1}）", layer.PackageName, PackageTypes.DirectoryNameOf(layerType)));

            return new LayerToggleOutcome(true, false, Loc.F("已卸载包「{0}」。", layer.PackageName), 0);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("卸载包层失败：{0}", packageName), ex);
            return FailToggle(Loc.F("卸载包失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 卸载包后清理对象库里不再被任何包层引用的旧文件，避免对象库只增不减。
    /// 原版文件本来就能从原始游戏目录还原，不需要常驻对象库。
    /// </summary>
    private static void PruneObjects(GameInstance instance)
    {
        CleanupOrphanObjects(instance);
    }

    /// <summary>清理实例对象库里已经不被任何包层引用的文件，返回（清理数量, 释放字节数）。</summary>
    public static (int Count, long Bytes) CleanupOrphanObjects(GameInstance instance)
    {
        var count = 0;
        long bytes = 0;

        try
        {
            if (instance is null) return (0, 0);

            var root = ObjectsRoot(instance);
            if (!Directory.Exists(root)) return (0, 0);

            var keep = LoadAll(instance)
                .SelectMany(layer => layer.Files)
                .Select(file => (file.Sha256 ?? string.Empty).Trim())
                .Where(hash => hash.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var file in Directory.EnumerateFiles(root))
            {
                var name = Path.GetFileName(file);
                if (keep.Contains(name)) continue;

                try
                {
                    var size = new FileInfo(file).Length;
                    File.Delete(file);
                    count++;
                    bytes += size;
                }
                catch (Exception ex)
                {
                    Log.Warn(Loc.F("清理对象库失败：{0}（{1}）", file, ex.Message));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("清理对象库失败：{0}", ex.Message));
        }

        return (count, bytes);
    }

    /// <summary>全量恢复原版后清空所有包层与对象库。</summary>
    public static void Reset(GameInstance instance)
    {
        if (instance is null) return;

        try
        {
            var layers = LayersRoot(instance);
            if (Directory.Exists(layers)) Directory.Delete(layers, recursive: true);

            var objects = ObjectsRoot(instance);
            if (Directory.Exists(objects)) Directory.Delete(objects, recursive: true);

            Log.Info(Loc.F("已清空实例「{0}」的包层与对象库。", instance.Name));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("清空包层记录失败：{0}", ex.Message));
        }
    }

    /// <summary>安装成功后为隔离实例写入包层清单。</summary>
    public static void RecordInstalledLayer(GameInstance instance, PackageType type, string recordName,
        string sourceName, IEnumerable<string> targetFiles)
    {
        if (instance is null || !instance.IsolationEnabled) return;

        EnsureInitialized(instance);

        var all = LoadAll(instance);
        var directoryName = PackageTypes.DirectoryNameOf(type);

        all.RemoveAll(layer =>
            string.Equals(layer.PackageType, directoryName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(layer.PackageName, recordName, StringComparison.OrdinalIgnoreCase));

        var sequence = all.Count == 0 ? 1 : all.Max(layer => layer.Sequence) + 1;
        var layer = new PackageLayer
        {
            PackageType = directoryName,
            PackageName = recordName,
            SourceName = string.IsNullOrWhiteSpace(sourceName) ? recordName : sourceName,
            Sequence = sequence,
            Enabled = true,
            InstalledAt = DateTime.Now
        };

        var root = instance.EffectiveGameDir;

        foreach (var raw in targetFiles)
        {
            var relative = PathGuard.NormalizeRelative(raw);
            if (relative.Length == 0) continue;

            var file = new PackageLayerFile { Path = relative };

            if (PathGuard.TryResolve(root, relative, out var full) && File.Exists(full))
            {
                // 只记大小与修改时间：不在这里逐个读取并哈希大文件，切换时按需再算
                var info = new FileInfo(full);
                file.Size = info.Length;
                file.LastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks;
            }

            layer.Files.Add(file);
        }

        layer.Normalize();
        SaveLayer(instance, layer);

        Log.Info(Loc.F("已记录包层：{0}（{1} 个文件，序号 {2}）", recordName, layer.Files.Count, layer.Sequence));
    }

    /// <summary>包层的稳定标识：<c>分类目录名/包名</c>，供包组合方案与优先级界面引用。</summary>
    public static string KeyOfLayer(PackageLayer layer) => KeyOf(layer.PackageType, layer.PackageName);

    /// <summary>列出被多个已启用包层同时改动的文件，以及当前生效的包（优先级最高者）。</summary>
    public static IReadOnlyList<LayerConflict> FindConflicts(GameInstance instance)
    {
        if (instance is null || !instance.IsolationEnabled) return [];

        EnsureInitialized(instance);

        var enabled = LoadAll(instance).Where(layer => layer.Enabled).ToList();
        if (enabled.Count < 2) return [];

        var groups = new Dictionary<string, List<PackageLayer>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var layer in enabled.OrderBy(layer => layer.Sequence))
        {
            foreach (var file in layer.Files)
            {
                var relative = PathGuard.NormalizeRelative(file.Path);
                if (relative.Length == 0) continue;

                if (!groups.TryGetValue(relative, out var list))
                {
                    list = [];
                    groups[relative] = list;
                    order.Add(relative);
                }

                if (!list.Any(item => SameLayer(item, layer))) list.Add(layer);
            }
        }

        var result = new List<LayerConflict>();

        foreach (var relative in order)
        {
            var layers = groups[relative];
            if (layers.Count < 2) continue;

            var sorted = layers.OrderByDescending(layer => layer.Sequence).ToList();
            result.Add(new LayerConflict(relative, sorted, sorted[0]));
        }

        return result;
    }

    /// <summary>
    /// 按给定的优先级顺序（高 → 低）重排全部包层并同步冲突文件到新的生效版本。
    /// 只调整顺序，不改变各包的启用 / 禁用状态；失败时回滚本次文件改动。
    /// </summary>
    public static LayerToggleOutcome ReorderByPriority(GameInstance instance, IReadOnlyList<string> keysHighFirst,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        OperationJournal? journal = null;
        var scratch = string.Empty;
        var sessions = new List<PackageSourceMap>();

        try
        {
            if (instance is null) return FailToggle(Loc.T("未指定实例"));
            if (!instance.IsolationEnabled) return FailToggle(Loc.T("只有开启版本隔离的实例才能调整包优先级。"));
            if (keysHighFirst is null || keysHighFirst.Count == 0) return FailToggle(Loc.T("没有可调整的包。"));
            if (!Directory.Exists(instance.EffectiveGameDir))
                return FailToggle(Loc.F("当前实例的游戏目录已不存在或被移动：{0}", instance.EffectiveGameDir));

            EnsureInitialized(instance);

            var allLayers = LoadAll(instance);
            if (allLayers.Count == 0) return FailToggle(Loc.T("当前实例没有包层记录。"));

            var byKey = new Dictionary<string, PackageLayer>(StringComparer.OrdinalIgnoreCase);
            foreach (var layer in allLayers) byKey[KeyOfLayer(layer)] = layer;

            var orderedKeys = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in keysHighFirst)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;

                var key = raw.Trim();
                if (!byKey.ContainsKey(key) || !seen.Add(key)) continue;
                orderedKeys.Add(key);
            }

            // 调用方漏传的层按原顺序放到末尾，避免凭空丢层
            foreach (var layer in allLayers.OrderBy(layer => layer.Sequence))
            {
                var key = KeyOfLayer(layer);
                if (seen.Add(key)) orderedKeys.Add(key);
            }

            var sequenceChanged = new List<PackageLayer>();
            var next = orderedKeys.Count;

            foreach (var key in orderedKeys)
            {
                var layer = byKey[key];
                var target = next--;
                if (layer.Sequence == target) continue;

                layer.Sequence = target;
                sequenceChanged.Add(layer);
            }

            if (sequenceChanged.Count == 0)
                return new LayerToggleOutcome(true, false, Loc.T("包优先级没有变化。"), 0);

            var conflictPaths = CollectConflictPaths(allLayers.Where(layer => layer.Enabled).ToList());

            if (conflictPaths.Count == 0)
            {
                foreach (var layer in sequenceChanged) SaveLayer(instance, layer);
                return new LayerToggleOutcome(true, false, Loc.T("已调整包优先级。"), 0);
            }

            var baseRoot = PathGuard.NormalizeRoot(instance.GameDir);
            var effectiveRoot = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
            var plans = new List<EditPlan>();

            foreach (var relative in conflictPaths)
            {
                token.ThrowIfCancellationRequested();

                var winner = allLayers
                    .Where(candidate => candidate.Enabled && FindFile(candidate, relative) is not null)
                    .OrderByDescending(candidate => candidate.Sequence)
                    .FirstOrDefault();

                if (!PathGuard.TryResolve(effectiveRoot, relative, out var destination))
                    throw new IOException(Loc.F("包层里的文件路径不合法：{0}", relative));

                var currentExists = File.Exists(destination);

                if (winner is null)
                {
                    var baseExists = PathGuard.TryResolve(baseRoot, relative, out var baseFull) && File.Exists(baseFull);

                    if (!baseExists)
                    {
                        if (currentExists) plans.Add(new EditPlan(EditKind.Delete, relative, string.Empty, string.Empty, null, null));
                        continue;
                    }

                    if (currentExists && FileContentEquals(baseFull, destination)) continue;

                    plans.Add(new EditPlan(EditKind.Copy, relative, baseFull, string.Empty, null, null));
                    continue;
                }

                var winnerFile = FindFile(winner, relative)!;

                if (currentExists && MatchesContent(winnerFile, destination)) continue;

                var expected = (winnerFile.Sha256 ?? string.Empty).Trim();
                var source = string.Empty;

                if (expected.Length > 0)
                {
                    var cached = ObjectPath(instance, expected);
                    if (File.Exists(cached)) source = cached;
                }

                if (source.Length == 0)
                {
                    var session = sessions.FirstOrDefault(item => SameLayer(item.Layer, winner));
                    if (session is null)
                    {
                        session = OpenSourceMap(instance, winner, out var error);
                        if (session is null)
                            return FailToggle(Loc.F("无法重新读取包「{0}」的源文件：{1}", winner.PackageName, error));

                        sessions.Add(session);
                    }

                    if (!session.TryGetSource(relative, out source))
                        return FailToggle(Loc.F("包「{0}」的源文件里找不到文件：{1}", winner.PackageName, relative));
                }

                plans.Add(new EditPlan(EditKind.Copy, relative, source, expected, winner, winnerFile));
            }

            var changed = 0;
            var dirtyLayers = new HashSet<PackageLayer>();

            if (plans.Count == 0)
            {
                foreach (var layer in sequenceChanged) SaveLayer(instance, layer);
                return new LayerToggleOutcome(true, false, Loc.T("已调整包优先级。"), 0);
            }

            scratch = Paths.ScratchFor(instance.EffectiveGameDir);
            journal = new OperationJournal(scratch);

            var deletedPaths = new List<string>();

            foreach (var plan in plans)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new ProgressSample((double)changed / plans.Count));

                if (!PathGuard.TryResolve(effectiveRoot, plan.RelativePath, out var destination))
                    throw new IOException(Loc.F("包层里的文件路径不合法：{0}", plan.RelativePath));

                if (File.Exists(destination) && journal.MoveToQuarantine(destination) is null)
                    throw new IOException(Loc.F("无法移走现有文件：{0}", destination));

                if (plan.Kind == EditKind.Delete)
                {
                    deletedPaths.Add(plan.RelativePath);
                    changed++;
                    continue;
                }

                var directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                journal.TrackCreated(destination);
                InvalidateHash(destination);
                DirectoryCopier.CopyFile(plan.SourcePath, destination);

                if (plan.ExpectedHash.Length > 0)
                {
                    var actual = Sha256OfFile(destination);
                    if (!HashEquals(actual, plan.ExpectedHash))
                        throw new IOException(Loc.F("文件校验失败：{0}", plan.RelativePath));
                }

                if (plan.WinnerFile is not null)
                {
                    var info = new FileInfo(destination);
                    plan.WinnerFile.Size = info.Length;
                    plan.WinnerFile.LastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks;
                    if (plan.ExpectedHash.Length > 0) plan.WinnerFile.Sha256 = plan.ExpectedHash;
                    if (plan.Winner is not null) dirtyLayers.Add(plan.Winner);
                }

                changed++;
            }

            if (token.IsCancellationRequested) throw new OperationCanceledException();

            journal.Commit();

            foreach (var layer in sequenceChanged) dirtyLayers.Add(layer);
            foreach (var layer in dirtyLayers)
            {
                try { SaveLayer(instance, layer); }
                catch (Exception ex) { Log.Warn(Loc.F("保存包层优先级失败：{0}（{1}）", layer.PackageName, ex.Message)); }
            }

            if (deletedPaths.Count > 0)
                DirectoryCopier.CleanEmptyDirectories(effectiveRoot, deletedPaths);

            progress?.Report(new ProgressSample(1));
            Log.Info(Loc.F("已调整包优先级：{0} 个顺序变化，{1} 个冲突文件同步", sequenceChanged.Count, changed));

            return new LayerToggleOutcome(true, false, Loc.T("已调整包优先级。"), changed);
        }
        catch (OperationCanceledException)
        {
            journal?.Rollback();
            return new LayerToggleOutcome(false, true, Loc.T("调整包优先级已取消，已回滚本次改动"), 0);
        }
        catch (Exception ex)
        {
            journal?.Rollback();
            Log.Error(Loc.T("调整包优先级失败"), ex);
            return FailToggle(Loc.F("调整包优先级失败：{0}", ex.Message));
        }
        finally
        {
            foreach (var session in sessions) session.Dispose();
            Paths.CleanupScratch(scratch);
        }
    }

    private static List<string> CollectConflictPaths(List<PackageLayer> enabled)
    {
        var groups = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var layer in enabled)
        {
            var layerKey = KeyOfLayer(layer);

            foreach (var file in layer.Files)
            {
                var relative = PathGuard.NormalizeRelative(file.Path);
                if (relative.Length == 0) continue;

                if (!groups.TryGetValue(relative, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    groups[relative] = set;
                }

                set.Add(layerKey);
            }
        }

        return groups.Where(pair => pair.Value.Count > 1).Select(pair => pair.Key).ToList();
    }

    // ————— 包源读取 —————

    /// <summary>从包管理器的源文件解析出「目标相对路径 → 源文件绝对路径」的映射。</summary>
    public sealed class PackageSourceMap : IDisposable
    {
        private readonly string _temporaryDirectory;
        private readonly Dictionary<string, string> _files;

        internal PackageSourceMap(PackageLayer layer, Dictionary<string, string> files, string temporaryDirectory)
        {
            Layer = layer;
            _files = files;
            _temporaryDirectory = temporaryDirectory;
        }

        internal PackageLayer Layer { get; }

        public bool TryGetSource(string relativePath, out string sourceFile)
        {
            var normalized = PathGuard.NormalizeRelative(relativePath);
            if (_files.TryGetValue(normalized, out var found))
            {
                sourceFile = found;
                return true;
            }

            sourceFile = string.Empty;
            return false;
        }

        public void Dispose()
        {
            if (string.IsNullOrWhiteSpace(_temporaryDirectory)) return;

            try
            {
                if (Directory.Exists(_temporaryDirectory)) Directory.Delete(_temporaryDirectory, recursive: true);
            }
            catch
            {
                // 临时目录清不掉不影响结果
            }
        }
    }

    private static PackageSourceMap? OpenSourceMap(GameInstance instance, PackageLayer layer, out string? error)
    {
        error = null;
        var extractDirectory = string.Empty;

        try
        {
            var type = PackageTypes.ParseOrNull(layer.PackageType) ?? PackageType.Ini;
            var entry = PackageLibrary.FindByRecordName(type, layer.SourceName)
                        ?? PackageLibrary.FindByRecordName(type, layer.PackageName);

            if (entry is null)
            {
                error = Loc.T("包目录里找不到这个包的源文件，请重新导入该包后再试。");
                return null;
            }

            var target = PackageInstaller.Describe(instance, type, entry.Name);
            var contentRoot = target.SourcePath;

            if (target.IsArchive)
            {
                extractDirectory = Path.Combine(Paths.ScratchFor(instance.EffectiveGameDir),
                    $"layer_{Guid.NewGuid():N}");
                Directory.CreateDirectory(extractDirectory);

                var extracted = ArchiveExtractor.Extract(target.SourcePath, extractDirectory, null, CancellationToken.None);
                if (!extracted.Success)
                {
                    error = extracted.Error ?? Loc.T("压缩包无法解压。");
                    TryDeleteDirectory(extractDirectory);
                    return null;
                }

                contentRoot = ArchiveExtractor.ResolveSingleTopDirectory(extractDirectory);
            }

            var files = BuildSourceMap(instance, contentRoot, target.TargetDirectory, entry.Name);
            return new PackageSourceMap(layer, files, extractDirectory);
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(extractDirectory);
            error = ex.Message;
            Log.Warn(Loc.F("读取包源文件失败：{0}（{1}）", layer.PackageName, ex.Message));
            return null;
        }
    }

    private static Dictionary<string, string> BuildSourceMap(GameInstance instance, string contentRoot,
        string targetDirectory, string packageName)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gameRoot = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var targetRoot = PathGuard.NormalizeRoot(targetDirectory);

        if (File.Exists(contentRoot))
        {
            var fileName = Path.GetFileName(contentRoot);
            if (fileName.Length == 0) fileName = packageName;

            var relative = PathGuard.NormalizeRelative(PathGuard.RelativeOf(gameRoot, Path.Combine(targetRoot, fileName)));
            if (relative.Length > 0) files[relative] = contentRoot;
            return files;
        }

        foreach (var sourceRelative in DirectoryCopier.ListFiles(contentRoot))
        {
            var target = Path.Combine(targetRoot, sourceRelative.Replace('/', Path.DirectorySeparatorChar));
            var relative = PathGuard.NormalizeRelative(PathGuard.RelativeOf(gameRoot, target));
            var source = Path.Combine(contentRoot, sourceRelative.Replace('/', Path.DirectorySeparatorChar));
            if (relative.Length > 0) files[relative] = source;
        }

        return files;
    }

    // ————— 包层读写 —————

    private static PackageLayer BuildMigratedLayer(GameInstance instance, PackageType type, InstallRecord record,
        long sequence)
    {
        var layer = new PackageLayer
        {
            PackageType = PackageTypes.DirectoryNameOf(type),
            PackageName = record.PackageName,
            SourceName = string.IsNullOrWhiteSpace(record.SourceArchive) ? record.PackageName : record.SourceArchive,
            Sequence = sequence,
            Enabled = true,
            InstalledAt = record.InstallTime
        };

        foreach (var raw in record.Files)
        {
            var relative = PathGuard.NormalizeRelative(raw);
            if (relative.Length == 0) continue;

            // 迁移层不写内容指纹：旧记录可能是多个包叠加后的结果，按需从包源重新读取更可靠
            layer.Files.Add(new PackageLayerFile { Path = relative });
        }

        layer.Normalize();
        return layer;
    }

    private static List<PackageLayer> LoadAll(GameInstance instance)
    {
        var result = new List<PackageLayer>();
        var root = LayersRoot(instance);

        if (!Directory.Exists(root)) return result;

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories))
            {
                var layer = ReadFrom(file);
                if (layer is not null) result.Add(layer);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("读取包层记录失败：{0}", ex.Message));
        }

        return result.OrderBy(layer => layer.Sequence).ToList();
    }

    private static PackageLayer? ReadLayer(GameInstance instance, PackageType type, string packageName)
    {
        var path = LayerPath(instance, type, packageName);
        return File.Exists(path) ? ReadFrom(path) : null;
    }

    private static PackageLayer? ReadFrom(string file)
    {
        try
        {
            var layer = JsonSerializer.Deserialize<PackageLayer>(File.ReadAllText(file), Options);
            layer?.Normalize();
            return layer;
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("包层记录解析失败：{0}（{1}）", file, ex.Message));
            return null;
        }
    }

    private static void SaveLayer(GameInstance instance, PackageLayer layer)
    {
        layer.Normalize();

        var path = LayerPath(instance, PackageTypes.ParseOrNull(layer.PackageType) ?? PackageType.Ini,
            layer.PackageName);
        var directory = Path.GetDirectoryName(path) ?? LayersRoot(instance);

        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(layer, Options));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static void DeleteLayer(GameInstance instance, PackageType type, string packageName)
    {
        var path = LayerPath(instance, type, packageName);

        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("删除包层记录失败：{0}（{1}）", path, ex.Message));
        }
    }

    private static string LayerPath(GameInstance instance, PackageType type, string packageName)
    {
        var name = packageName.Trim();
        if (PackageTypes.IsArchiveExtension(Path.GetExtension(name)))
            name = Path.GetFileNameWithoutExtension(name);

        var safeName = PathGuard.SanitizeFileName(name);
        return Path.Combine(LayersRoot(instance), PackageTypes.DirectoryNameOf(type), safeName + ".json");
    }

    // ————— 辅助 —————

    private readonly record struct EditPlan(EditKind Kind, string RelativePath, string SourcePath, string ExpectedHash,
        PackageLayer? Winner, PackageLayerFile? WinnerFile);

    private enum EditKind
    {
        Copy,
        Delete
    }

    private static PackageLayerFile? FindFile(PackageLayer layer, string relative)
    {
        foreach (var file in layer.Files)
        {
            if (string.Equals(PathGuard.NormalizeRelative(file.Path), relative, StringComparison.OrdinalIgnoreCase))
                return file;
        }

        return null;
    }

    private static bool SameLayer(PackageLayer left, PackageLayer right)
        => string.Equals(left.PackageType, right.PackageType, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(left.PackageName, right.PackageName, StringComparison.OrdinalIgnoreCase);

    private static string KeyOf(string packageType, string packageName)
        => packageType + "/" + packageName;

    private static string ObjectPath(GameInstance instance, string hash)
        => Path.Combine(ObjectsRoot(instance), hash.Trim().ToLowerInvariant());

    private static bool MatchesContent(PackageLayerFile file, string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return false;

            var info = new FileInfo(fullPath);

            // 大小 + 修改时间一致：零读取快速判定为同一内容
            if (file.LastWriteTimeUtcTicks > 0 &&
                file.Size == info.Length &&
                file.LastWriteTimeUtcTicks == info.LastWriteTimeUtc.Ticks)
                return true;

            if (file.Sha256.Length == 0) return false;

            return HashEquals(Sha256OfFile(fullPath), file.Sha256);
        }
        catch
        {
            return false;
        }
    }

    private static bool FileContentEquals(string left, string right)
    {
        try
        {
            if (!File.Exists(left) || !File.Exists(right)) return false;

            var a = new FileInfo(left);
            var b = new FileInfo(right);

            // 大小不同直接判定不同；大小相同再用哈希确认，哈希结果有缓存
            if (a.Length != b.Length) return false;

            return HashEquals(Sha256OfFile(left), Sha256OfFile(right));
        }
        catch
        {
            return false;
        }
    }

    private static void InvalidateHash(string path)
    {
        try { HashCache.TryRemove(Path.GetFullPath(path), out _); }
        catch { }
    }

    private static string Sha256OfFile(string path)
    {
        FileInfo info;
        string fullPath;

        try
        {
            fullPath = Path.GetFullPath(path);
            info = new FileInfo(fullPath);
        }
        catch
        {
            return string.Empty;
        }

        if (HashCache.TryGetValue(fullPath, out var cached) &&
            cached.Size == info.Length &&
            cached.Ticks == info.LastWriteTimeUtc.Ticks)
            return cached.Hash;

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            1024 * 1024, FileOptions.SequentialScan);
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();

        if (HashCache.Count > 20000) HashCache.Clear();
        HashCache[fullPath] = (info.Length, info.LastWriteTimeUtc.Ticks, hash);
        return hash;
    }

    private static bool HashEquals(string left, string right)
        => string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(),
            StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;

        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // 清理临时目录失败不影响结果
        }
    }

    private static LayerToggleOutcome FailToggle(string message)
    {
        Log.Warn(Loc.F("包层操作失败：{0}", message));
        return new LayerToggleOutcome(false, false, message, 0);
    }
}
