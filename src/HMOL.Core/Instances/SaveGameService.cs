using System.IO;
using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.App;
using HMOL.Core.Backup;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.Core.Instances;

/// <summary>实例游戏目录里的一个存档 / 对局记录文件。</summary>
public sealed record SaveFileEntry(string RelativePath, string Name, string Kind, long SizeBytes, DateTime ModifiedAt)
{
    public string Detail => Loc.F("{0} · {1:yyyy-MM-dd HH:mm}", BackupService.FormatSize(SizeBytes), ModifiedAt);
}

/// <summary>一次存档备份（zip 压缩包 + 同名 json 元数据）。</summary>
public sealed class SaveBackupEntry
{
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    public int FileCount { get; set; }

    /// <summary>备份前的原始文件总大小（不是压缩包大小）。</summary>
    public long SizeBytes { get; set; }

    public long ArchiveBytes { get; set; }

    public bool Auto { get; set; }

    [JsonIgnore]
    public string Detail
    {
        get
        {
            var zipSize = BackupService.FormatSize(ArchiveBytes > 0 ? ArchiveBytes : SizeBytes);
            var tag = Auto ? Loc.T("自动") : Loc.T("手动");
            return Loc.F("{0} 个文件 · {1} · {2:yyyy-MM-dd HH:mm} · {3}", FileCount, zipSize, CreatedAt, tag);
        }
    }
}

/// <summary>
/// 存档管理：列出、备份、还原、导入导出、删除实例游戏目录下的 <c>Saved Games</c> 与 <c>对局记录</c>。
/// 备份固定放在实例自己的数据目录 <c>instances\&lt;id&gt;\save-backups</c>，不进游戏目录。
/// 启动前自动备份默认开启，保留份数由设置控制。
/// </summary>
public static class SaveGameService
{
    /// <summary>纳入管理的游戏目录子目录名。</summary>
    public static readonly string[] ManagedRoots = ["Saved Games", "对局记录"];

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public static string BackupsRoot(GameInstance instance) => Path.Combine(instance.InstanceDirectory, "save-backups");

    /// <summary>列出当前实例游戏目录里的存档与对局记录。</summary>
    public static IReadOnlyList<SaveFileEntry> ListSaves(GameInstance instance)
    {
        var result = new List<SaveFileEntry>();
        if (instance is null) return result;

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        if (root.Length == 0 || !Directory.Exists(root)) return result;

        foreach (var folder in ManagedRoots)
        {
            var directory = Path.Combine(root, folder);
            if (!Directory.Exists(directory)) continue;

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(file);
                    if (name.Length == 0 || name.StartsWith('.') ||
                        string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                        continue;

                    FileInfo info;
                    try { info = new FileInfo(file); } catch { continue; }

                    var relative = PathGuard.NormalizeRelative(Path.GetRelativePath(root, file));
                    if (relative.Length == 0) continue;

                    result.Add(new SaveFileEntry(relative, name,
                        folder == "对局记录" ? Loc.T("对局记录") : Loc.T("存档"),
                        info.Length, info.LastWriteTime));
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("读取存档目录失败：{0}（{1}）", directory, ex.Message));
            }
        }

        return result
            .OrderByDescending(item => item.ModifiedAt)
            .ThenBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>列出存档备份，按时间倒序。</summary>
    public static IReadOnlyList<SaveBackupEntry> ListBackups(GameInstance instance)
    {
        var result = new List<SaveBackupEntry>();
        if (instance is null) return result;

        var root = BackupsRoot(instance);
        if (!Directory.Exists(root)) return result;

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.zip"))
            {
                var info = new FileInfo(file);
                SaveBackupEntry? entry = null;

                var meta = file + ".json";
                if (File.Exists(meta))
                {
                    try
                    {
                        entry = JsonSerializer.Deserialize<SaveBackupEntry>(File.ReadAllText(meta), Options);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(Loc.F("读取存档备份信息失败：{0}（{1}）", meta, ex.Message));
                    }
                }

                if (entry is null)
                {
                    entry = new SaveBackupEntry
                    {
                        Path = file,
                        Name = System.IO.Path.GetFileNameWithoutExtension(file),
                        CreatedAt = info.CreationTime,
                        ArchiveBytes = info.Length
                    };

                    try
                    {
                        using var archive = ZipFile.OpenRead(file);
                        entry.FileCount = archive.Entries.Count(item => !string.IsNullOrEmpty(item.Name));
                        entry.SizeBytes = archive.Entries.Where(item => !string.IsNullOrEmpty(item.Name))
                            .Sum(item => item.Length);
                    }
                    catch
                    {
                        // 元数据缺失且压缩包读不了时仍列出，方便用户手动处理
                    }
                }

                entry.Path = file;
                entry.ArchiveBytes = info.Length;
                if (entry.Name.Length == 0) entry.Name = System.IO.Path.GetFileNameWithoutExtension(file);
                if (entry.CreatedAt == default) entry.CreatedAt = info.CreationTime;

                result.Add(entry);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("列举存档备份失败：{0}", ex.Message));
        }

        return result.OrderByDescending(item => item.CreatedAt).ToList();
    }

    /// <summary>手动 / 自动备份当前实例的存档与对局记录；没有可备份的文件时返回 false。</summary>
    public static bool Backup(GameInstance instance, bool auto, out string message,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        message = string.Empty;
        if (instance is null)
        {
            message = Loc.T("未指定实例。");
            return false;
        }

        var files = ListSaves(instance);
        if (files.Count == 0)
        {
            message = Loc.T("当前实例里没有存档或对局记录可备份。");
            return false;
        }

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var backups = BackupsRoot(instance);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var zipPath = Path.Combine(backups, stamp + ".zip");
        var metaPath = zipPath + ".json";

        try
        {
            Directory.CreateDirectory(backups);

            long totalBytes = 0;
            int count = 0;
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();

                    if (!PathGuard.TryResolve(root, file.RelativePath, out var full) || !File.Exists(full))
                        continue;

                    var entry = archive.CreateEntry(file.RelativePath, CompressionLevel.Fastest);
                    entry.LastWriteTime = File.GetLastWriteTime(full);

                    using var source = File.OpenRead(full);
                    using var destination = entry.Open();
                    source.CopyTo(destination);

                    totalBytes += new FileInfo(full).Length;
                    count++;
                    progress?.Report(new ProgressSample((double)count / files.Count));
                }
            }

            var info = new SaveBackupEntry
            {
                Path = zipPath,
                Name = stamp,
                CreatedAt = DateTime.Now,
                FileCount = count,
                SizeBytes = totalBytes,
                ArchiveBytes = new FileInfo(zipPath).Length,
                Auto = auto
            };

            var tempMeta = metaPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tempMeta, JsonSerializer.Serialize(info, Options));
            File.Move(tempMeta, metaPath, overwrite: true);

            PruneBackups(instance);

            message = auto
                ? Loc.F("已自动备份存档（{0} 个文件）。", count)
                : Loc.F("已创建存档备份「{0}」（{1} 个文件）。", stamp, count);

            Log.Info(Loc.F("存档备份完成：{0}（{1} 个文件，{2}）", stamp, count, BackupService.FormatSize(info.ArchiveBytes)));
            return true;
        }
        catch (OperationCanceledException)
        {
            TryDelete(zipPath);
            TryDelete(metaPath);
            message = Loc.T("存档备份已取消。");
            return false;
        }
        catch (Exception ex)
        {
            TryDelete(zipPath);
            TryDelete(metaPath);
            Log.Error(Loc.F("存档备份失败：{0}", instance.Name), ex);
            message = Loc.F("存档备份失败：{0}", ex.Message);
            return false;
        }
    }

    /// <summary>启动前自动备份（设置开关打开时调用），失败只记日志不打扰启动。</summary>
    public static void AutoBackupBeforeLaunch(GameInstance instance)
    {
        try
        {
            if (instance is null || !SettingsStore.Current.AutoBackupSavesOnLaunch) return;

            if (Backup(instance, auto: true, out var message))
                Log.Info(Loc.F("启动前自动备份：{0}", message));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("启动前自动备份存档失败：{0}", ex.Message));
        }
    }

    /// <summary>还原存档备份：先用备份内容替换 <c>Saved Games</c> 与 <c>对局记录</c>，失败会尽量恢复原状。</summary>
    public static (bool Success, string Message) Restore(GameInstance instance, SaveBackupEntry backup,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (instance is null) return (false, Loc.T("未指定实例。"));
        if (backup is null || !File.Exists(backup.Path)) return (false, Loc.T("备份文件不存在。"));

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var scratch = Path.Combine(Paths.ScratchFor(instance.EffectiveGameDir), "saverestore_" + Guid.NewGuid().ToString("N"));
        var quarantine = Path.Combine(scratch, "old");
        var extracted = Path.Combine(scratch, "new");
        var movedOld = new List<(string Target, string Saved)>();

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(extracted);

            int count = 0;
            using (var archive = ZipFile.OpenRead(backup.Path))
            {
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();

                    var relative = PathGuard.NormalizeRelative(entry.FullName);
                    if (relative.Length == 0 || !IsManaged(relative)) continue;

                    if (!PathGuard.TryResolve(extracted, relative, out var destination))
                        throw new IOException(Loc.F("备份里的文件路径不合法：{0}", entry.FullName));

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    var directory = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    entry.ExtractToFile(destination, overwrite: true);
                    count++;
                    progress?.Report(new ProgressSample((double)count / Math.Max(1, archive.Entries.Count)));
                }
            }

            if (count == 0)
                return (false, Loc.T("这个备份里没有可还原的存档或对局记录。"));

            Directory.CreateDirectory(quarantine);

            foreach (var folder in ManagedRoots)
            {
                var target = Path.Combine(root, folder);
                if (!Directory.Exists(target)) continue;

                var saved = Path.Combine(quarantine, folder);
                Directory.Move(target, saved);
                movedOld.Add((target, saved));
            }

            foreach (var folder in ManagedRoots)
            {
                var source = Path.Combine(extracted, folder);
                var target = Path.Combine(root, folder);
                if (Directory.Exists(source)) Directory.Move(source, target);
            }

            progress?.Report(new ProgressSample(1));
            Log.Info(Loc.F("已还原存档备份「{0}」：{1} 个文件", backup.Name, count));
            return (true, Loc.F("已还原存档备份「{0}」（{1} 个文件）。", backup.Name, count));
        }
        catch (OperationCanceledException)
        {
            RollbackRestore(root, movedOld, quarantine);
            return (false, Loc.T("还原存档已取消。"));
        }
        catch (Exception ex)
        {
            RollbackRestore(root, movedOld, quarantine);
            Log.Error(Loc.F("还原存档备份失败：{0}", backup.Name), ex);
            return (false, Loc.F("还原存档失败：{0}", ex.Message));
        }
        finally
        {
            TryDeleteDirectory(scratch);
        }
    }

    public static bool DeleteBackup(SaveBackupEntry backup, out string message)
    {
        message = string.Empty;
        if (backup is null) return false;

        try
        {
            if (File.Exists(backup.Path)) File.Delete(backup.Path);
            if (File.Exists(backup.Path + ".json")) File.Delete(backup.Path + ".json");
            message = Loc.F("已删除存档备份「{0}」。", backup.Name);
            return true;
        }
        catch (Exception ex)
        {
            message = Loc.F("删除存档备份失败：{0}", ex.Message);
            return false;
        }
    }

    /// <summary>把一份存档备份导出到外部 zip 文件，方便换机器或备份到别处。</summary>
    public static (bool Success, string Message) ExportBackup(SaveBackupEntry backup, string targetZip)
    {
        if (backup is null || !File.Exists(backup.Path)) return (false, Loc.T("备份文件不存在。"));
        if (string.IsNullOrWhiteSpace(targetZip)) return (false, Loc.T("未指定导出文件。"));

        try
        {
            if (string.Equals(Path.GetFullPath(backup.Path), Path.GetFullPath(targetZip), StringComparison.OrdinalIgnoreCase))
                return (false, Loc.T("导出路径不能和备份文件本身相同。"));

            var directory = Path.GetDirectoryName(targetZip);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            File.Copy(backup.Path, targetZip, overwrite: true);
            Log.Info(Loc.F("已导出存档备份「{0}」到 {1}", backup.Name, targetZip));
            return (true, Loc.F("已导出存档备份「{0}」到：\n{1}", backup.Name, targetZip));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导出存档备份失败：{0}", backup?.Name ?? string.Empty), ex);
            return (false, Loc.F("导出存档备份失败：{0}", ex.Message));
        }
    }

    /// <summary>从外部 zip 导入一份存档备份到当前实例的备份列表（不直接覆盖当前存档）。</summary>
    public static (bool Success, string Message) ImportBackup(GameInstance instance, string sourceZip)
    {
        if (instance is null) return (false, Loc.T("未指定实例。"));
        if (string.IsNullOrWhiteSpace(sourceZip) || !File.Exists(sourceZip))
            return (false, Loc.T("导入文件不存在。"));

        try
        {
            int count = 0;
            long totalBytes = 0;

            using (var archive = ZipFile.OpenRead(sourceZip))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    var relative = PathGuard.NormalizeRelative(entry.FullName);
                    if (relative.Length == 0 || !IsManaged(relative)) continue;

                    count++;
                    totalBytes += entry.Length;
                }
            }

            if (count == 0)
                return (false, Loc.T("压缩包里没有可导入的存档或对局记录。"));

            var backups = BackupsRoot(instance);
            Directory.CreateDirectory(backups);

            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            var zipPath = Path.Combine(backups, stamp + ".zip");
            var metaPath = zipPath + ".json";

            File.Copy(sourceZip, zipPath, overwrite: false);

            var info = new SaveBackupEntry
            {
                Path = zipPath,
                Name = stamp,
                CreatedAt = DateTime.Now,
                FileCount = count,
                SizeBytes = totalBytes,
                ArchiveBytes = new FileInfo(zipPath).Length,
                Auto = false
            };

            var tempMeta = metaPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tempMeta, JsonSerializer.Serialize(info, Options));
            File.Move(tempMeta, metaPath, overwrite: true);

            Log.Info(Loc.F("已导入存档备份：{0}（{1} 个文件）", stamp, count));
            return (true, Loc.F("已导入存档备份（{0} 个文件），可在备份列表里选择并还原。", count));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入存档备份失败：{0}", sourceZip), ex);
            return (false, Loc.F("导入存档备份失败：{0}", ex.Message));
        }
    }

    /// <summary>删除选中的存档文件。</summary>
    public static (int Deleted, int Failed) DeleteSaves(GameInstance instance, IReadOnlyList<SaveFileEntry> files)
    {
        if (instance is null || files is null || files.Count == 0) return (0, 0);

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var deleted = 0;
        var failed = 0;
        var relatives = new List<string>();

        foreach (var file in files)
        {
            if (!PathGuard.TryResolve(root, file.RelativePath, out var full) || !IsManaged(file.RelativePath))
            {
                failed++;
                continue;
            }

            try
            {
                if (!File.Exists(full))
                {
                    failed++;
                    continue;
                }

                File.Delete(full);
                deleted++;
                relatives.Add(file.RelativePath);
            }
            catch (Exception ex)
            {
                failed++;
                Log.Warn(Loc.F("删除存档失败：{0}（{1}）", full, ex.Message));
            }
        }

        if (relatives.Count > 0) DirectoryCopier.CleanEmptyDirectories(root, relatives);
        return (deleted, failed);
    }

    /// <summary>把选中的存档导出成一个 zip；entries 为空时导出全部存档。</summary>
    public static (bool Success, string Message) Export(GameInstance instance, IReadOnlyList<SaveFileEntry>? files,
        string targetZip, IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (instance is null) return (false, Loc.T("未指定实例。"));
        if (string.IsNullOrWhiteSpace(targetZip)) return (false, Loc.T("未指定导出文件。"));

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        var items = files is { Count: > 0 } ? files : ListSaves(instance);
        if (items.Count == 0) return (false, Loc.T("当前实例里没有存档或对局记录可导出。"));

        try
        {
            var directory = Path.GetDirectoryName(targetZip);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            int count = 0;
            using (var archive = ZipFile.Open(targetZip, ZipArchiveMode.Create))
            {
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();

                    if (!PathGuard.TryResolve(root, item.RelativePath, out var full) || !File.Exists(full))
                        continue;

                    var entry = archive.CreateEntry(item.RelativePath, CompressionLevel.Fastest);
                    entry.LastWriteTime = File.GetLastWriteTime(full);

                    using var source = File.OpenRead(full);
                    using var destination = entry.Open();
                    source.CopyTo(destination);
                    count++;
                    progress?.Report(new ProgressSample((double)count / items.Count));
                }
            }

            progress?.Report(new ProgressSample(1));
            return (true, Loc.F("已导出 {0} 个存档文件到：\n{1}", count, targetZip));
        }
        catch (OperationCanceledException)
        {
            TryDelete(targetZip);
            return (false, Loc.T("导出存档已取消。"));
        }
        catch (Exception ex)
        {
            TryDelete(targetZip);
            Log.Error(Loc.T("导出存档失败"), ex);
            return (false, Loc.F("导出存档失败：{0}", ex.Message));
        }
    }

    /// <summary>导入存档：支持本启动器导出的 zip，或单个存档文件（落到 Saved Games）。</summary>
    public static (bool Success, string Message) Import(GameInstance instance, string sourcePath,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (instance is null) return (false, Loc.T("未指定实例。"));
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return (false, Loc.T("导入文件不存在。"));

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);
        if (root.Length == 0) return (false, Loc.T("实例游戏目录不可用。"));

        try
        {
            Directory.CreateDirectory(root);

            if (string.Equals(Path.GetExtension(sourcePath), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                int count = 0;
                using var archive = ZipFile.OpenRead(sourcePath);

                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();

                    var relative = PathGuard.NormalizeRelative(entry.FullName);
                    if (relative.Length == 0) continue;

                    // 没有顶层目录的 zip 也按存档放进 Saved Games，避免散落到游戏根目录
                    if (!IsManaged(relative))
                        relative = PathGuard.NormalizeRelative(Path.Combine("Saved Games", relative));

                    if (!PathGuard.TryResolve(root, relative, out var destination))
                        continue;

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    var directory = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    entry.ExtractToFile(destination, overwrite: true);
                    count++;
                    progress?.Report(new ProgressSample((double)count / Math.Max(1, archive.Entries.Count)));
                }

                progress?.Report(new ProgressSample(1));
                return count == 0
                    ? (false, Loc.T("压缩包里没有可导入的存档文件。"))
                    : (true, Loc.F("已导入 {0} 个存档文件。", count));
            }

            var name = Path.GetFileName(sourcePath);
            var targetRelative = PathGuard.NormalizeRelative(Path.Combine("Saved Games", name));
            if (!PathGuard.TryResolve(root, targetRelative, out var target))
                return (false, Loc.T("无法确定存档落点。"));

            var targetDirectory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetDirectory)) Directory.CreateDirectory(targetDirectory);

            DirectoryCopier.CopyFile(sourcePath, target);
            return (true, Loc.F("已导入存档：{0}", name));
        }
        catch (OperationCanceledException)
        {
            return (false, Loc.T("导入存档已取消。"));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入存档失败：{0}", sourcePath), ex);
            return (false, Loc.F("导入存档失败：{0}", ex.Message));
        }
    }

    private static void PruneBackups(GameInstance instance) => PruneOldBackups(instance);

    /// <summary>按设置里的保留份数清理多余的旧存档备份，返回实际删除的份数。</summary>
    public static int PruneOldBackups(GameInstance instance)
    {
        if (instance is null) return 0;

        var keep = Math.Max(1, SettingsStore.Current.SaveBackupKeepCount);
        var entries = ListBackups(instance);
        var removed = 0;

        foreach (var entry in entries.Skip(keep))
        {
            TryDelete(entry.Path);
            TryDelete(entry.Path + ".json");
            removed++;
        }

        if (removed > 0) Log.Info(Loc.F("已清理 {0} 份旧存档备份", removed));
        return removed;
    }

    private static void RollbackRestore(string root, List<(string Target, string Saved)> movedOld, string quarantine)
    {
        // 先删掉已经搬入的新目录，再把旧目录搬回去
        foreach (var folder in ManagedRoots)
        {
            var target = Path.Combine(root, folder);

            try
            {
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("回滚存档目录失败：{0}（{1}）", target, ex.Message));
            }
        }

        foreach (var (target, saved) in movedOld)
        {
            try
            {
                if (Directory.Exists(saved)) Directory.Move(saved, target);
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("恢复原存档目录失败：{0}（{1}）", target, ex.Message));
            }
        }
    }

    private static bool IsManaged(string relative)
    {
        var normalized = PathGuard.NormalizeRelative(relative);
        foreach (var folder in ManagedRoots)
        {
            if (normalized.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); } catch { }
    }
}
