using System.IO;
using System.Text.Json;
using HMOL.Core.App;
using HMOL.Core.Games;
using HMOL.Core.IO;
using HMOL.Core.Logging;
using HMOL.Core.Localization;
using HMOL.Core.Packages;

namespace HMOL.Core.Instances;

/// <summary>实例操作的返回：成功与否 + 给用户看的说明（沿用旧版 (ok, message) 的形式）。</summary>
public sealed record InstanceResult(bool Success, string Message);

/// <summary>
/// 实例的增删改查与导入导出。校验规则完全按旧版 <c>InstanceManager</c>：
/// 名称非空且唯一、路径必须是有效的心灵终结目录、同一路径不能被两个实例共用
/// （打开「同文件夹多实例」后这条放开，见 <see cref="Settings.AllowSharedGameDir"/>）。
/// </summary>
public static class InstanceManager
{
    /// <summary>实例体积缓存：Id → (目录修改时间, 字节数)。</summary>
    private static readonly Dictionary<string, (DateTime Stamp, long Size)> SizeCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly object SizeCacheGate = new();

    /// <summary>落盘的体积缓存：重启后打开实例页先显示上次结果，再后台静默刷新。</summary>
    private sealed class SizeCacheEntry
    {
        public long Size { get; set; }
        public long StampUtcTicks { get; set; }
        public string Directory { get; set; } = string.Empty;
    }

    private static readonly Dictionary<string, SizeCacheEntry> PersistedSizes = new(StringComparer.OrdinalIgnoreCase);
    private static bool _sizeCacheLoaded;

    private static string SizeCacheFile => Path.Combine(Paths.Cache, "instance-sizes.json");

    public static IReadOnlyList<GameInstance> All => InstanceStore.All;

    public static GameInstance? Current => InstanceStore.Current;

    /// <summary>新增实例（对应旧版 add_instance）。</summary>
    public static InstanceResult Add(string name, string? path, string note = "",
        GameKind kind = GameKind.MentalOmega, string? executable = null,
        IReadOnlyList<InstanceVersion>? versions = null, bool isolateData = false,
        IEnumerable<string>? tags = null, bool pinned = false)
    {
        var instanceName = (name ?? string.Empty).Trim();
        var gameDir = GameLocator.NormalizePath(path);

        if (instanceName.Length == 0 || gameDir.Length == 0)
            return new InstanceResult(false, Loc.T("实例名称和路径不能为空"));

        if (All.Any(item => string.Equals(item.Name, instanceName, StringComparison.OrdinalIgnoreCase)))
            return new InstanceResult(false, Loc.T("实例名称已存在"));

        // 配了版本时目录按第一个版本的主程序校验（与单独指定主程序同一套放宽规则）
        var checkExecutable = !string.IsNullOrWhiteSpace(executable)
            ? executable
            : versions?.FirstOrDefault(item => item is not null && !string.IsNullOrWhiteSpace(item.Executable))?.Executable;

        if (!GameLocator.IsGameDirectory(gameDir, kind, checkExecutable))
            return new InstanceResult(false, InvalidDirectoryMessage(kind, checkExecutable));

        if (versions is not null)
        {
            foreach (var version in versions)
            {
                if (version is null || string.IsNullOrWhiteSpace(version.Executable)) continue;

                if (GameLocator.ResolveExecutable(gameDir, version.Executable) is null)
                    return new InstanceResult(false, Loc.F("版本「{0}」的主程序不存在：{1}", version.DisplayName, version.Executable));
            }
        }

        // 同一目录多实例：默认禁止；打开「同文件夹多实例」或本实例开启版本隔离后放行
        if (!isolateData && !SettingsStore.Current.AllowSharedGameDir &&
            All.Any(item => GameLocator.IsSamePath(item.GameDir, gameDir)))
            return new InstanceResult(false, Loc.T("该游戏路径已被其他实例使用"));

        var instance = new GameInstance
        {
            Name = instanceName,
            GameDir = gameDir,
            Note = (note ?? string.Empty).Trim(),
            Kind = kind,
            Executable = NormalizeExecutable(gameDir, executable),
            IsolationEnabled = isolateData,
            Tags = tags is null ? [] : tags.ToList(),
            Pinned = pinned
        };

        ApplyVersions(instance, versions);

        if (isolateData && !IsolationService.EnsureProfile(instance, out var isolationError))
            return new InstanceResult(false, Loc.F("创建版本隔离目录失败：{0}", isolationError));

        EnsureDirectories(instance);
        InstanceStore.Upsert(instance);

        if (InstanceStore.Current is null) InstanceStore.SetCurrent(instance);

        Log.Info(Loc.F("已创建实例「{0}」：{1}", instance.Name, instance.GameDir));
        return new InstanceResult(true, Loc.F("实例「{0}」创建成功", instanceName));
    }

    /// <summary>
    /// 把版本列表写进实例：每个可执行文件按同一套规则规整（目录内相对、目录外绝对），
    /// 并让 <see cref="GameInstance.Executable"/> 跟着第一个版本走——只认 Executable 的旧路径也就照样能用。
    /// </summary>
    private static void ApplyVersions(GameInstance instance, IReadOnlyList<InstanceVersion>? versions)
    {
        if (versions is null) return;

        var normalized = versions
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Executable))
            .Select(item => new InstanceVersion
            {
                Name = (item.Name ?? string.Empty).Trim(),
                Executable = NormalizeExecutable(instance.GameDir, item.Executable)
            })
            .ToList();

        instance.Versions = normalized;

        if (normalized.Count > 0) instance.Executable = normalized[0].Executable;
    }

    /// <summary>
    /// 编辑实例：名称 / 路径 / 备注 / 游戏类型 / 主程序 / 版本列表可以只改其中一部分（对应旧版 update_instance）。
    /// 传了 <paramref name="newVersions"/> 就整份替换版本列表（空列表表示恢复成「按类型自动探测」）。
    /// </summary>
    public static InstanceResult Update(string instanceId, string? newName = null, string? newPath = null,
        string? newNote = null, GameKind? newKind = null, string? newExecutable = null,
        IReadOnlyList<InstanceVersion>? newVersions = null, bool? newIsolationEnabled = null,
        IEnumerable<string>? newTags = null, bool? newPinned = null)
    {
        var instance = InstanceStore.FindById(instanceId);
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        if (newName is not null && !string.Equals(newName, instance.Name, StringComparison.Ordinal))
        {
            var name = newName.Trim();
            if (name.Length == 0) return new InstanceResult(false, Loc.T("实例名称不能为空"));

            if (All.Any(item => !ReferenceEquals(item, instance) &&
                                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                return new InstanceResult(false, Loc.T("实例名称已存在"));

            instance.Name = name;
        }

        var targetKind = newKind ?? instance.Kind;
        var targetExecutable = newExecutable is null ? instance.Executable : newExecutable;

        // 传了版本列表时，目录校验按第一个版本的主程序走（与单独指定主程序同一套放宽规则）
        var versionsChanged = newVersions is not null;

        if (versionsChanged)
        {
            var first = newVersions!.FirstOrDefault(item => item is not null && !string.IsNullOrWhiteSpace(item.Executable));
            if (first is not null) targetExecutable = first.Executable;

            foreach (var version in newVersions!)
            {
                if (version is null || string.IsNullOrWhiteSpace(version.Executable)) continue;

                // 目录可能同时被改：按新目录解析
                var checkDir = GameLocator.NormalizePath(newPath ?? instance.GameDir);
                if (GameLocator.ResolveExecutable(checkDir, version.Executable) is null)
                    return new InstanceResult(false, Loc.F("版本「{0}」的主程序不存在：{1}", version.DisplayName, version.Executable));
            }
        }

        var pathChanged = newPath is not null && !GameLocator.IsSamePath(newPath, instance.GameDir);
        var targetIsolationEnabled = newIsolationEnabled ?? instance.IsolationEnabled;

        if (pathChanged && instance.IsolationEnabled && targetIsolationEnabled)
            return new InstanceResult(false, Loc.T("已开启版本隔离的实例不能直接修改游戏目录，请先关闭版本隔离再改目录。"));

        var kindChanged = newKind is not null && newKind.Value != instance.Kind;
        var executableChanged = newExecutable is not null &&
                                !string.Equals(NormalizeExecutable(instance.GameDir, newExecutable),
                                    instance.Executable, StringComparison.OrdinalIgnoreCase);

        var targetDir = pathChanged ? GameLocator.NormalizePath(newPath) : instance.GameDir;

        // 只有目录 / 类型 / 主程序 / 版本真的变了才重新校验，避免「只改备注」也被坏目录挡住
        if (pathChanged || kindChanged || executableChanged || versionsChanged)
        {
            if (!GameLocator.IsGameDirectory(targetDir, targetKind, targetExecutable))
                return new InstanceResult(false, InvalidDirectoryMessage(targetKind, targetExecutable));

            if (pathChanged && !targetIsolationEnabled && !SettingsStore.Current.AllowSharedGameDir &&
                All.Any(item => !ReferenceEquals(item, instance) &&
                                GameLocator.IsSamePath(item.GameDir, targetDir)))
                return new InstanceResult(false, Loc.T("该游戏路径已被其他实例使用"));

            instance.GameDir = targetDir;
            instance.Kind = targetKind;

            // 先落版本（它会把 Executable 对齐到第一个版本），再按目标主程序收尾
            if (versionsChanged) ApplyVersions(instance, newVersions);

            instance.Executable = NormalizeExecutable(targetDir, targetExecutable);
        }

        if (newNote is not null) instance.Note = newNote.Trim();
        if (newTags is not null) instance.Tags = newTags.ToList();
        if (newPinned is not null) instance.Pinned = newPinned.Value;

        if (newIsolationEnabled is not null)
        {
            if (newIsolationEnabled.Value)
            {
                var previousEnabled = instance.IsolationEnabled;
                var previousDir = instance.IsolatedGameDir;
                instance.IsolationEnabled = true;

                if (!IsolationService.EnsureProfile(instance, out var isolationError))
                {
                    instance.IsolationEnabled = previousEnabled;
                    instance.IsolatedGameDir = previousDir;
                    return new InstanceResult(false, Loc.F("创建版本隔离目录失败：{0}", isolationError));
                }
            }
            else
            {
                instance.IsolationEnabled = false;
            }
        }
        else if (instance.IsolationEnabled && !IsolationService.EnsureProfile(instance, out var ensureError))
        {
            return new InstanceResult(false, Loc.F("隔离目录不可用：{0}", ensureError));
        }

        InstanceStore.Upsert(instance);

        return new InstanceResult(true, Loc.T("实例信息已更新"));
    }

    /// <summary>
    /// 主程序落盘形式：位于游戏目录内时只存相对文件名（换目录、导入导出后仍可用），
    /// 目录外才存绝对路径；文件不存在则存空串（等同自动探测）。
    /// </summary>
    private static string NormalizeExecutable(string gameDir, string? executable)
    {
        var resolved = GameLocator.ResolveExecutable(gameDir, executable);
        if (resolved is null) return string.Empty;

        return PathGuard.IsInside(gameDir, resolved)
            ? Path.GetRelativePath(gameDir, resolved)
            : resolved;
    }

    /// <summary>目录校验失败时给用户的原因，「其它 Mod」要额外提醒去指定主程序。</summary>
    private static string InvalidDirectoryMessage(GameKind kind, string? executable)
        => kind == GameKind.Other && string.IsNullOrWhiteSpace(executable)
            ? Loc.T("「其它红警 Mod」需要先指定一个可执行文件。")
            : Loc.T("指定路径不是有效的游戏目录（或是主程序文件不存在）。");

    /// <summary>置顶 / 取消置顶实例。置顶的实例在实例列表与主页切换列表中优先显示。</summary>
    public static InstanceResult SetPinned(string instanceId, bool pinned)
    {
        var instance = InstanceStore.FindById(instanceId);
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        if (instance.Pinned == pinned) return new InstanceResult(true, Loc.T("实例信息已更新"));

        instance.Pinned = pinned;
        InstanceStore.Upsert(instance);

        Log.Info(pinned ? Loc.F("已置顶实例「{0}」", instance.Name) : Loc.F("已取消置顶实例「{0}」", instance.Name));
        return new InstanceResult(true, pinned ? Loc.F("已置顶实例「{0}」", instance.Name) : Loc.F("已取消置顶实例「{0}」", instance.Name));
    }

    /// <summary>重命名实例（对应旧版 rename_instance）。</summary>
    public static InstanceResult Rename(string instanceId, string newName)
    {
        var instance = InstanceStore.FindById(instanceId);
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        var name = (newName ?? string.Empty).Trim();
        if (name.Length == 0) return new InstanceResult(false, Loc.T("实例名称不能为空"));

        if (All.Any(item => !ReferenceEquals(item, instance) &&
                            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            return new InstanceResult(false, Loc.T("实例名称已存在"));

        var oldName = instance.Name;
        instance.Name = name;

        InstanceStore.Upsert(instance);

        return new InstanceResult(true, Loc.F("实例重命名成功：「{0}」→「{1}」", oldName, name));
    }

    /// <summary>删除实例：配置文件与 <c>instances\&lt;id&gt;\</c> 一并删除（对应旧版 remove_instance）。</summary>
    public static InstanceResult Remove(string instanceId)
    {
        var instance = InstanceStore.FindById(instanceId);
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        var name = instance.Name;
        lock (SizeCacheGate)
        {
            SizeCache.Remove(instanceId);
            EnsureSizeCacheLoaded();
            if (PersistedSizes.Remove(instanceId)) SaveSizeCache();
        }

        if (!InstanceStore.Delete(instance, out var error))
            return new InstanceResult(false, Loc.F("删除实例时出错：{0}", error));

        IsolationService.DeleteProfile(instance);

        return new InstanceResult(true, Loc.F("实例「{0}」已删除", name));
    }

    /// <summary>把某个实例设为当前实例（对应旧版 set_current_instance）。</summary>
    public static bool SetCurrent(string? instanceId)
    {
        var instance = InstanceStore.FindById(instanceId);

        if (instance is null)
        {
            InstanceStore.SetCurrent(null);
            return false;
        }

        InstanceStore.SetCurrent(instance);
        return true;
    }

    /// <summary>实例数据目录（<c>instances\&lt;id&gt;\</c>）。对应旧版 open_instance_directory。</summary>
    public static string DirectoryOf(string instanceId) => Paths.InstanceDir(instanceId);

    /// <summary>导出实例到压缩包（对应旧版 export_instance）。</summary>
    public static InstanceResult Export(string instanceId, string exportPath,
        System.IO.Compression.CompressionLevel level = System.IO.Compression.CompressionLevel.Optimal,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default,
        IReadOnlyCollection<string>? lockedSettings = null)
    {
        var instance = InstanceStore.FindById(instanceId);
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        return InstanceArchive.Export(instance, exportPath, level, progress, token, lockedSettings);
    }

    /// <summary>从压缩包导入实例（对应旧版 import_instance），返回新实例的 Id。</summary>
    public static (InstanceResult Result, string? InstanceId) Import(string archivePath,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
        => InstanceArchive.Import(archivePath, progress, token);

    /// <summary>保存按实例的启动兼容性选项（只影响 Windows 启动方式，不改游戏配置）。</summary>
    public static InstanceResult UpdateLaunchOptions(string instanceId, bool runAsAdmin, bool preferHighPerformanceGpu,
        string? processPriority)
    {
        var instance = InstanceStore.FindById(instanceId);
        if (instance is null) return new InstanceResult(false, Loc.T("实例不存在"));

        instance.RunAsAdmin = runAsAdmin;
        instance.PreferHighPerformanceGpu = preferHighPerformanceGpu;
        instance.ProcessPriority = Launch.LaunchOptionsService.NormalizePriority(processPriority);

        InstanceStore.Upsert(instance);
        Log.Info(Loc.F("已更新实例「{0}」的启动选项", instance.Name));
        return new InstanceResult(true, Loc.F("实例「{0}」的启动选项已更新", instance.Name));
    }

    /// <summary>
    /// 复制实例：创建一份新的实例配置并建立自己的隔离目录；
    /// 源实例开启了版本隔离时，还会按原顺序用包库里的源文件重建已安装包、包层启用状态与包组合方案。
    /// </summary>
    public static (InstanceResult Result, string? InstanceId) Duplicate(string sourceId, string? newName = null,
        bool includePackages = true, IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();

        var source = InstanceStore.FindById(sourceId);
        if (source is null) return (new InstanceResult(false, Loc.T("实例不存在")), null);

        var name = (newName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            var stem = source.Name + Loc.T(" 副本");
            name = stem;

            for (var i = 2; All.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)); i++)
                name = Loc.F("{0} {1}", stem, i);
        }

        if (All.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            return (new InstanceResult(false, Loc.T("实例名称已存在")), null);

        if (!source.IsolationEnabled && !SettingsStore.Current.AllowSharedGameDir)
        {
            return (new InstanceResult(false,
                Loc.T("未开启版本隔离的实例不能直接复制到同一游戏目录；请先为原实例开启版本隔离，或打开「同文件夹多实例」。")), null);
        }

        if (!GameLocator.IsGameDirectory(source.GameDir, source.Kind, source.EffectiveExecutable))
            return (new InstanceResult(false, Loc.T("原实例的游戏目录已不可用，无法复制。")), null);

        var created = new GameInstance
        {
            Id = GameInstance.NewId(),
            Name = name,
            GameDir = source.GameDir,
            Note = source.Note,
            Kind = source.Kind,
            Executable = source.Executable,
            IsolationEnabled = source.IsolationEnabled,
            RunAsAdmin = source.RunAsAdmin,
            PreferHighPerformanceGpu = source.PreferHighPerformanceGpu,
            ProcessPriority = source.ProcessPriority,
            Tags = source.Tags.ToList(),
            Versions = source.Versions
                .Select(version => new InstanceVersion { Name = version.Name, Executable = version.Executable })
                .ToList()
        };

        token.ThrowIfCancellationRequested();

        if (created.IsolationEnabled && !IsolationService.EnsureProfile(created, out var isolationError))
            return (new InstanceResult(false, Loc.F("创建版本隔离目录失败：{0}", isolationError)), null);

        EnsureDirectories(created);
        InstanceStore.Upsert(created);

        if (InstanceStore.Current is null) InstanceStore.SetCurrent(created);

        var failures = new List<string>();
        var clonedLayers = 0;

        if (includePackages && source.IsolationEnabled)
        {
            try
            {
                var layers = PackageLayerService.List(source);

                foreach (var layer in layers.OrderBy(item => item.Sequence))
                {
                    token.ThrowIfCancellationRequested();

                    var type = PackageTypes.ParseOrNull(layer.PackageType);
                    if (type is null) continue;

                    var entry = PackageLibrary.FindByRecordName(type.Value, layer.SourceName)
                                ?? PackageLibrary.FindByRecordName(type.Value, layer.PackageName);

                    if (entry is null)
                    {
                        failures.Add(Loc.F("{0}：包源文件缺失", layer.PackageName));
                        continue;
                    }

                    var outcome = PackageInstaller.Install(created, type.Value, entry.Name,
                        CopyConflictPolicy.Overwrite, progress, token);

                    if (!outcome.Success)
                    {
                        failures.Add(Loc.F("{0}：{1}", layer.PackageName, outcome.Message));
                        continue;
                    }

                    clonedLayers++;

                    if (!layer.Enabled)
                    {
                        var off = PackageLayerService.SetEnabled(created, type.Value, layer.PackageName, false, progress, token);
                        if (!off.Success) failures.Add(Loc.F("{0}：{1}", layer.PackageName, off.Message));
                    }
                }

                // 包组合方案只记录启用清单，直接复制 JSON 文件即可
                try
                {
                    var from = PackagePresetService.PresetsRoot(source);
                    var to = PackagePresetService.PresetsRoot(created);

                    if (Directory.Exists(from))
                    {
                        Directory.CreateDirectory(to);
                        foreach (var file in Directory.EnumerateFiles(from, "*.json"))
                            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(Loc.F("复制包组合方案失败：{0}", ex.Message));
                }
            }
            catch (OperationCanceledException)
            {
                return (new InstanceResult(false, Loc.T("复制实例已取消（新实例已创建，可在空白配置基础上继续使用）。")), created.Id);
            }
            catch (Exception ex)
            {
                Log.Error(Loc.F("复制实例的包层失败：{0}", source.Name), ex);
                failures.Add(ex.Message);
            }
        }

        var message = Loc.F("实例「{0}」已复制为「{1}」", source.Name, created.Name);

        if (includePackages && source.IsolationEnabled && clonedLayers > 0)
            message += Loc.F("，并重建了 {0} 个已安装包", clonedLayers);
        else if (includePackages && !source.IsolationEnabled)
            message += Loc.T("（原实例未开启版本隔离，仅复制了实例配置）");

        if (failures.Count > 0)
        {
            message += Loc.F("\n有 {0} 个包未能重建：\n{1}", failures.Count,
                string.Join("\n", failures.Take(5).Select(item => "  · " + item)));

            if (failures.Count > 5) message += Loc.F("\n  … 另外 {0} 个", failures.Count - 5);
        }

        Log.Info(Loc.F("已复制实例「{0}」→「{1}」（包层 {2} 个，失败 {3} 个）",
            source.Name, created.Name, clonedLayers, failures.Count));

        return (new InstanceResult(true, message), created.Id);
    }

    /// <summary>
    /// 取上次算好的实例体积（内存缓存 → 落盘缓存），用于界面秒显示；没算过返回 null。
    /// 不校验目录是否变动，调用方随后可以用 <see cref="GetSize"/> 静默刷新。
    /// </summary>
    public static long? GetCachedSize(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return null;

        lock (SizeCacheGate)
        {
            if (SizeCache.TryGetValue(instanceId, out var memory)) return memory.Size;

            EnsureSizeCacheLoaded();
            if (PersistedSizes.TryGetValue(instanceId, out var entry) && entry.Size >= 0) return entry.Size;
        }

        return null;
    }

    /// <summary>
    /// 统计实例游戏目录的体积。默认用「目录修改时间 + 缓存」避免每次都全量扫描
    /// （对应旧版 get_instance_size 的缓存策略）；缓存同时落盘到 <c>Cache\instance-sizes.json</c>，
    /// 重启后打开实例页可以先显示上次结果，再由后台静默刷新。
    /// </summary>
    public static long GetSize(string instanceId, bool force = false)
    {
        var instance = InstanceStore.FindById(instanceId);
        if (instance is null) return 0;

        // 隔离实例统计实际运行的隔离目录，非隔离实例仍统计原始游戏目录
        var directory = instance.EffectiveGameDir;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return 0;

        var normalizedDir = GameLocator.NormalizePath(directory);

        DateTime stamp;
        try
        {
            stamp = Directory.GetLastWriteTime(directory);
        }
        catch
        {
            stamp = DateTime.MinValue;
        }

        if (!force)
        {
            lock (SizeCacheGate)
            {
                if (SizeCache.TryGetValue(instanceId, out var cached) && cached.Stamp == stamp)
                    return cached.Size;

                EnsureSizeCacheLoaded();

                // 落盘缓存里的目录与时间戳都对得上就直接复用，连扫描都省了
                if (PersistedSizes.TryGetValue(instanceId, out var persisted) &&
                    persisted.StampUtcTicks == stamp.Ticks &&
                    string.Equals(persisted.Directory, normalizedDir, StringComparison.OrdinalIgnoreCase))
                {
                    if (SizeCache.Count > 64) SizeCache.Clear();
                    SizeCache[instanceId] = (stamp, persisted.Size);
                    return persisted.Size;
                }
            }
        }

        var size = IO.DirectoryCopier.GetSize(directory);

        lock (SizeCacheGate)
        {
            if (SizeCache.Count > 64) SizeCache.Clear();
            SizeCache[instanceId] = (stamp, size);

            EnsureSizeCacheLoaded();
            PersistedSizes[instanceId] = new SizeCacheEntry
            {
                Size = size,
                StampUtcTicks = stamp.Ticks,
                Directory = normalizedDir
            };
            SaveSizeCache();
        }

        return size;
    }

    private static void EnsureSizeCacheLoaded()
    {
        if (_sizeCacheLoaded) return;
        _sizeCacheLoaded = true;

        try
        {
            if (!File.Exists(SizeCacheFile)) return;

            var entries = JsonSerializer.Deserialize<Dictionary<string, SizeCacheEntry>>(File.ReadAllText(SizeCacheFile));
            if (entries is null) return;

            foreach (var (id, entry) in entries)
            {
                if (string.IsNullOrWhiteSpace(id) || entry is null || entry.Size < 0) continue;
                PersistedSizes[id] = entry;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("读取实例体积缓存失败：{0}", ex.Message));
        }
    }

    private static void SaveSizeCache()
    {
        try
        {
            Directory.CreateDirectory(Paths.Cache);

            var temp = SizeCacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(PersistedSizes));
            File.Move(temp, SizeCacheFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("写入实例体积缓存失败：{0}", ex.Message));
        }
    }

    /// <summary>确保实例的数据目录存在（对应旧版 _ensure_instance_dirs）。</summary>
    public static void EnsureDirectories(GameInstance instance)
    {
        try
        {
            Directory.CreateDirectory(instance.InstallRecordsDirectory);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("创建实例目录失败：{0}", instance.InstanceDirectory), ex);
        }
    }
}
