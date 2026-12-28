using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.Core.Packages;

/// <summary>
/// 隔离实例的一套包组合方案：只记录保存时启用的包层标识。
/// 应用方案时，当前实例里所有包层都会按这份清单切换启用状态——
/// 清单里的启用，没在清单里的禁用，所以方案天然包含「原版（空方案）」。
/// </summary>
public sealed class PackagePreset
{
    public string Name { get; set; } = string.Empty;

    /// <summary>启用中的包层标识（<c>分类目录名/包名</c>）。</summary>
    public List<string> EnabledKeys { get; set; } = [];

    public DateTime SavedAt { get; set; } = DateTime.Now;
}

/// <summary>应用包组合方案的结果。</summary>
public sealed record PresetApplyOutcome(bool Success, bool Cancelled, string Message, int ChangedCount);

/// <summary>包组合方案的导出文件结构（导出 / 导入共用）。</summary>
public sealed class PackagePresetBundle
{
    public int Version { get; set; } = 1;

    public List<PackagePreset> Presets { get; set; } = [];
}

/// <summary>
/// 隔离实例的包组合方案存储：每个实例的数据目录下 <c>presets\&lt;名称&gt;.json</c>。
/// 方案只存启用状态，不复制包文件，也不影响包层本身的内容。
/// </summary>
public static class PackagePresetService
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

    public static string PresetsRoot(GameInstance instance) => Path.Combine(instance.InstanceDirectory, "presets");

    public static IReadOnlyList<PackagePreset> List(GameInstance instance)
    {
        var result = new List<PackagePreset>();
        if (instance is null) return result;

        var root = PresetsRoot(instance);
        if (!Directory.Exists(root)) return result;

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.json"))
            {
                try
                {
                    var preset = JsonSerializer.Deserialize<PackagePreset>(File.ReadAllText(file), Options);
                    if (preset is null || string.IsNullOrWhiteSpace(preset.Name)) continue;

                    preset.EnabledKeys = (preset.EnabledKeys ?? [])
                        .Where(key => !string.IsNullOrWhiteSpace(key))
                        .Select(key => key.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    result.Add(preset);
                }
                catch (Exception ex)
                {
                    Log.Warn(Loc.F("读取包组合方案失败：{0}（{1}）", file, ex.Message));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("列举包组合方案失败：{0}", ex.Message));
        }

        return result.OrderBy(preset => preset.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool Exists(GameInstance instance, string name)
    {
        var path = PresetPath(instance, name);
        return path.Length > 0 && File.Exists(path);
    }

    /// <summary>保存当前所有隔离包层的启用状态为命名方案；同名覆盖。</summary>
    public static (bool Success, string Message) SaveCurrent(GameInstance instance, string name)
    {
        if (instance is null || !instance.IsolationEnabled)
            return (false, Loc.T("只有开启版本隔离的实例才能保存包组合方案。"));

        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) return (false, Loc.T("方案名称不能为空。"));

        var path = PresetPath(instance, trimmed);
        if (path.Length == 0) return (false, Loc.T("方案名称不合法，请换一个名称。"));

        try
        {
            var layers = PackageLayerService.List(instance);
            var preset = new PackagePreset
            {
                Name = trimmed,
                SavedAt = DateTime.Now,
                EnabledKeys = layers
                    .Where(layer => layer.Enabled)
                    .OrderBy(layer => layer.Sequence)
                    .Select(PackageLayerService.KeyOfLayer)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };

            Directory.CreateDirectory(PresetsRoot(instance));
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(preset, Options));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            Log.Info(Loc.F("已保存包组合方案「{0}」：启用 {1} 个包", trimmed, preset.EnabledKeys.Count));
            return (true, Loc.F("已保存方案「{0}」（启用 {1} 个包）。", trimmed, preset.EnabledKeys.Count));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("保存包组合方案失败：{0}", trimmed), ex);
            return (false, Loc.F("保存方案失败：{0}", ex.Message));
        }
    }

    public static (bool Success, string Message) Delete(GameInstance instance, string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) return (false, Loc.T("未选择方案。"));

        var path = PresetPath(instance, trimmed);

        try
        {
            if (path.Length == 0 || !File.Exists(path))
                return (false, Loc.F("方案「{0}」不存在。", trimmed));

            File.Delete(path);
            Log.Info(Loc.F("已删除包组合方案「{0}」", trimmed));
            return (true, Loc.F("已删除方案「{0}」。", trimmed));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("删除包组合方案失败：{0}", trimmed), ex);
            return (false, Loc.F("删除方案失败：{0}", ex.Message));
        }
    }

    /// <summary>把实例的包层切换到指定方案，并同步文件内容。</summary>
    public static PresetApplyOutcome Apply(GameInstance instance, PackagePreset preset,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (instance is null) return new PresetApplyOutcome(false, false, Loc.T("未指定实例"), 0);
        if (!instance.IsolationEnabled)
            return new PresetApplyOutcome(false, false, Loc.T("只有开启版本隔离的实例才能应用包组合方案。"), 0);
        if (preset is null) return new PresetApplyOutcome(false, false, Loc.T("未选择方案。"), 0);

        try
        {
            var layers = PackageLayerService.List(instance);
            if (layers.Count == 0)
                return new PresetApplyOutcome(true, false, Loc.F("方案「{0}」已应用（当前实例没有已安装的包）。", preset.Name), 0);

            var desired = new HashSet<string>(
                preset.EnabledKeys.Select(key => key.Trim()).Where(key => key.Length > 0),
                StringComparer.OrdinalIgnoreCase);

            var changed = 0;
            var failures = new List<string>();

            // 先关掉方案里不需要的包，再按安装顺序启用需要的包，避免中途出现两个版本叠加
            foreach (var layer in layers.Where(layer => layer.Enabled && !desired.Contains(PackageLayerService.KeyOfLayer(layer))))
            {
                token.ThrowIfCancellationRequested();
                var type = PackageTypes.ParseOrNull(layer.PackageType);
                if (type is null) continue;

                var outcome = PackageLayerService.SetEnabled(instance, type.Value, layer.PackageName, false, progress, token);

                if (outcome.Cancelled)
                    return new PresetApplyOutcome(false, true, Loc.T("应用方案已取消。"), changed);

                if (!outcome.Success)
                {
                    failures.Add(Loc.F("{0}：{1}", layer.PackageName, outcome.Message));
                    continue;
                }

                if (outcome.ChangedFiles > 0) changed++;
            }

            foreach (var layer in layers
                         .Where(layer => !layer.Enabled && desired.Contains(PackageLayerService.KeyOfLayer(layer)))
                         .OrderBy(layer => layer.Sequence))
            {
                token.ThrowIfCancellationRequested();
                var type = PackageTypes.ParseOrNull(layer.PackageType);
                if (type is null) continue;

                var outcome = PackageLayerService.SetEnabled(instance, type.Value, layer.PackageName, true, progress, token);

                if (outcome.Cancelled)
                    return new PresetApplyOutcome(false, true, Loc.T("应用方案已取消。"), changed);

                if (!outcome.Success)
                {
                    failures.Add(Loc.F("{0}：{1}", layer.PackageName, outcome.Message));
                    continue;
                }

                if (outcome.ChangedFiles > 0) changed++;
            }

            if (failures.Count > 0)
            {
                var detail = string.Join("\n", failures.Take(6));
                if (failures.Count > 6) detail += Loc.F("\n… 另外 {0} 个", failures.Count - 6);

                Log.Warn(Loc.F("应用包组合方案「{0}」有 {1} 个包未能切换：{2}", preset.Name, failures.Count, detail));
                return new PresetApplyOutcome(false, false,
                    Loc.F("方案「{0}」已应用，但有 {1} 个包未能切换：\n{2}", preset.Name, failures.Count, detail), changed);
            }

            Log.Info(Loc.F("已应用包组合方案「{0}」，切换 {1} 个包", preset.Name, changed));
            return new PresetApplyOutcome(true, false, Loc.F("已应用方案「{0}」。", preset.Name), changed);
        }
        catch (OperationCanceledException)
        {
            return new PresetApplyOutcome(false, true, Loc.T("应用方案已取消。"), 0);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("应用包组合方案失败：{0}", preset?.Name ?? string.Empty), ex);
            return new PresetApplyOutcome(false, false, Loc.F("应用方案失败：{0}", ex.Message), 0);
        }
    }

    /// <summary>包组合方案分享码的固定前缀（JSON → GZip → Base64）。</summary>
    public const string SharePrefix = "HMOL-PRESET-V1:";

    /// <summary>解压后的 JSON 体积上限，避免异常内容撑爆内存。</summary>
    private const int MaxShareJsonBytes = 256 * 1024;

    private static readonly JsonSerializerOptions ShareOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>把一个包组合方案编码成可复制粘贴的分享码（只含方案名与启用清单，不含包文件）。</summary>
    public static string EncodeShare(PackagePreset preset)
    {
        var copy = new PackagePreset
        {
            Name = (preset?.Name ?? string.Empty).Trim(),
            SavedAt = DateTime.Now,
            EnabledKeys = (preset?.EnabledKeys ?? [])
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(copy, ShareOptions);

        using var buffer = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(json, 0, json.Length);
        }

        return SharePrefix + Convert.ToBase64String(buffer.ToArray());
    }

    /// <summary>解析包组合方案分享码；失败时 <paramref name="error"/> 是可直接展示的原因。</summary>
    public static bool TryDecodeShare(string? text, out PackagePreset? preset, out string error)
    {
        preset = null;
        error = string.Empty;

        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = Loc.T("请先粘贴分享码。");
            return false;
        }

        if (!value.StartsWith(SharePrefix, StringComparison.OrdinalIgnoreCase))
        {
            error = Loc.T("分享码格式不正确（应以 HMOL-PRESET-V1: 开头）。");
            return false;
        }

        var body = value[SharePrefix.Length..].Trim();

        try
        {
            var builder = new System.Text.StringBuilder(body.Length);
            foreach (var ch in body)
            {
                if (!char.IsWhiteSpace(ch)) builder.Append(ch);
            }

            var compressed = Convert.FromBase64String(builder.ToString());

            using var input = new MemoryStream(compressed);
            using var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress);
            using var output = new MemoryStream();

            var buffer = new byte[8192];
            int read;

            while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                if (output.Length > MaxShareJsonBytes)
                {
                    error = Loc.T("分享码内容过大，无法解析。");
                    return false;
                }
            }

            var parsed = JsonSerializer.Deserialize<PackagePreset>(output.ToArray(), ShareOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Name))
            {
                error = Loc.T("分享码里没有有效的包组合方案。");
                return false;
            }

            parsed.Name = parsed.Name.Trim();
            parsed.EnabledKeys = (parsed.EnabledKeys ?? [])
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            preset = parsed;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or System.IO.InvalidDataException or JsonException or IOException)
        {
            error = Loc.T("分享码无法解析，可能复制不完整或已损坏。");
            Log.Warn(Loc.F("解析包方案分享码失败：{0}", ex.Message));
            return false;
        }
    }

    /// <summary>从分享码导入一个包组合方案（同名覆盖）。</summary>
    public static (bool Success, int Imported, int Skipped, string Message) ImportShareCode(GameInstance instance, string code)
    {
        if (instance is null || !instance.IsolationEnabled)
            return (false, 0, 0, Loc.T("只有开启版本隔离的实例才能导入包组合方案。"));

        if (!TryDecodeShare(code, out var preset, out var error) || preset is null)
            return (false, 0, 0, error);

        return ImportPresets(instance, [preset]);
    }

    /// <summary>把当前实例的全部包组合方案导出成一个 JSON 文件，方便备份或分享给其它实例。</summary>
    public static (bool Success, string Message) ExportAll(GameInstance instance, string targetFile)
    {
        if (instance is null || !instance.IsolationEnabled)
            return (false, Loc.T("只有开启版本隔离的实例才能导出包组合方案。"));

        var presets = List(instance);
        if (presets.Count == 0) return (false, Loc.T("当前实例还没有保存任何包组合方案。"));

        try
        {
            var directory = Path.GetDirectoryName(targetFile);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var bundle = new PackagePresetBundle { Presets = presets.ToList() };
            var temp = targetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(bundle, Options));
                File.Move(temp, targetFile, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            Log.Info(Loc.F("已导出包组合方案：{0} 个方案 → {1}", presets.Count, targetFile));
            return (true, Loc.F("已导出 {0} 个包组合方案。", presets.Count));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导出包组合方案失败：{0}", targetFile), ex);
            return (false, Loc.F("导出包组合方案失败：{0}", ex.Message));
        }
    }

    /// <summary>从 JSON 文件导入包组合方案；同名方案会覆盖，返回导入 / 跳过数量。</summary>
    public static (bool Success, int Imported, int Skipped, string Message) ImportAll(GameInstance instance, string sourceFile)
    {
        if (instance is null || !instance.IsolationEnabled)
            return (false, 0, 0, Loc.T("只有开启版本隔离的实例才能导入包组合方案。"));
        if (string.IsNullOrWhiteSpace(sourceFile) || !File.Exists(sourceFile))
            return (false, 0, 0, Loc.T("导入文件不存在。"));

        try
        {
            var json = File.ReadAllText(sourceFile);
            var presets = new List<PackagePreset>();

            try
            {
                var bundle = JsonSerializer.Deserialize<PackagePresetBundle>(json, Options);
                if (bundle?.Presets is { Count: > 0 }) presets.AddRange(bundle.Presets);
            }
            catch
            {
                // 也兼容只包含一个方案的 JSON
            }

            if (presets.Count == 0)
            {
                var single = JsonSerializer.Deserialize<PackagePreset>(json, Options);
                if (single is not null) presets.Add(single);
            }

            if (presets.Count == 0)
                return (false, 0, 0, Loc.T("文件里没有可导入的包组合方案。"));

            return ImportPresets(instance, presets);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入包组合方案失败：{0}", sourceFile), ex);
            return (false, 0, 0, Loc.F("导入包组合方案失败：{0}", ex.Message));
        }
    }

    /// <summary>把一组包组合方案写进实例（同名覆盖）；文件导入与分享码导入共用。</summary>
    private static (bool Success, int Imported, int Skipped, string Message) ImportPresets(
        GameInstance? instance, IReadOnlyList<PackagePreset> presets)
    {
        if (instance is null || !instance.IsolationEnabled)
            return (false, 0, 0, Loc.T("只有开启版本隔离的实例才能导入包组合方案。"));

        try
        {
            Directory.CreateDirectory(PresetsRoot(instance));

            var imported = 0;
            var skipped = 0;

            foreach (var preset in presets)
            {
                var name = (preset?.Name ?? string.Empty).Trim();
                var path = PresetPath(instance, name);

                if (path.Length == 0 || preset is null)
                {
                    skipped++;
                    continue;
                }

                preset.Name = name;
                preset.EnabledKeys = (preset.EnabledKeys ?? [])
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .Select(key => key.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // 导入的方案统一记成当前时间，避免旧时间显得像本机历史记录
                preset.SavedAt = DateTime.Now;

                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

                try
                {
                    File.WriteAllText(temp, JsonSerializer.Serialize(preset, Options));
                    File.Move(temp, path, overwrite: true);
                    imported++;
                }
                catch (Exception ex)
                {
                    Log.Warn(Loc.F("写入导入的包组合方案失败：{0}（{1}）", name, ex.Message));
                    skipped++;
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
            }

            if (imported == 0)
            {
                Log.Warn(Loc.F("导入包组合方案失败：没有可写入的方案（跳过 {0} 个）", skipped));
                return (false, 0, skipped, Loc.T("没有导入任何包组合方案，请检查文件内容。"));
            }

            Log.Info(Loc.F("已导入包组合方案：{0} 个成功，{1} 个跳过", imported, skipped));
            return (true, imported, skipped,
                skipped > 0
                    ? Loc.F("已导入 {0} 个包组合方案，另有 {1} 个无效或失败已跳过。", imported, skipped)
                    : Loc.F("已导入 {0} 个包组合方案。", imported));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入包组合方案失败：{0}", instance?.Name ?? string.Empty), ex);
            return (false, 0, 0, Loc.F("导入包组合方案失败：{0}", ex.Message));
        }
    }

    /// <summary>一次性启用或禁用当前实例的全部包层；复用包组合方案的切换逻辑。</summary>
    public static PresetApplyOutcome SetAllLayers(GameInstance instance, bool enabled,
        IProgress<ProgressSample>? progress = null, CancellationToken token = default)
    {
        if (instance is null) return new PresetApplyOutcome(false, false, Loc.T("未指定实例"), 0);
        if (!instance.IsolationEnabled)
            return new PresetApplyOutcome(false, false, Loc.T("只有开启版本隔离的实例才能批量切换包。"), 0);

        var layers = PackageLayerService.List(instance);
        if (layers.Count == 0)
        {
            return new PresetApplyOutcome(true, false,
                enabled ? Loc.T("当前实例没有可启用的包。") : Loc.T("当前实例没有可禁用的包。"), 0);
        }

        var preset = new PackagePreset
        {
            Name = enabled ? Loc.T("全部启用") : Loc.T("全部禁用"),
            EnabledKeys = enabled
                ? layers.OrderBy(layer => layer.Sequence).Select(PackageLayerService.KeyOfLayer).ToList()
                : []
        };

        return Apply(instance, preset, progress, token);
    }

    private static string PresetPath(GameInstance? instance, string name)
    {
        if (instance is null) return string.Empty;

        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) return string.Empty;

        var safe = PathGuard.SanitizeFileName(trimmed);
        return safe.Length == 0 ? string.Empty : Path.Combine(PresetsRoot(instance), safe + ".json");
    }
}
