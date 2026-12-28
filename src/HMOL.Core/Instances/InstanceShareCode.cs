using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.Games;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.Core.Instances;

/// <summary>
/// 实例配置分享码里携带的内容：只有启动器侧的实例配置，不含游戏文件、存档与绝对路径。
/// 接收方粘贴分享码后选择自己的游戏目录即可创建实例。
/// </summary>
public sealed class InstanceSharePayload
{
    public string Format { get; set; } = InstanceShareCode.FormatName;

    public int Version { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;

    public GameKind Kind { get; set; } = GameKind.MentalOmega;

    /// <summary>主程序：位于游戏目录内时是相对文件名；分享时绝对路径会被收成文件名。</summary>
    public string Executable { get; set; } = string.Empty;

    public List<InstanceVersion> Versions { get; set; } = [];

    public List<string> Tags { get; set; } = [];

    public bool IsolationEnabled { get; set; }

    public bool RunAsAdmin { get; set; }

    public bool PreferHighPerformanceGpu { get; set; }

    public string ProcessPriority { get; set; } = "Normal";

    /// <summary>导出者锁定的设置项（见 <see cref="InstanceLockKinds"/>）；旧分享码没有这个字段时为空。</summary>
    public List<string> LockedSettings { get; set; } = [];
}

/// <summary>
/// 实例配置的轻量分享码：JSON → GZip → Base64，带固定前缀 <see cref="Prefix"/>。
/// 与完整实例包（<see cref="InstanceArchive"/>）互补：分享码只还原实例配置，几秒就能发出去。
/// </summary>
public static class InstanceShareCode
{
    public const string FormatName = "hmol-instance-config";

    public const string Prefix = "HMOL-CFG-V1:";

    private const int CurrentVersion = 1;

    /// <summary>解压后的 JSON 体积上限，避免恶意分享码撑爆内存。</summary>
    private const int MaxJsonBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>把实例配置编码成分享码文本。</summary>
    public static string Encode(GameInstance instance)
    {
        var payload = new InstanceSharePayload
        {
            Name = instance.Name,
            Note = instance.Note,
            Kind = instance.Kind,
            Executable = ShareExecutable(instance.Executable),
            Versions = instance.Versions
                .Where(version => version is not null && !string.IsNullOrWhiteSpace(version.Executable))
                .Select(version => new InstanceVersion
                {
                    Name = version.Name,
                    Executable = ShareExecutable(version.Executable)
                })
                .ToList(),
            Tags = instance.Tags.ToList(),
            IsolationEnabled = instance.IsolationEnabled,
            RunAsAdmin = instance.RunAsAdmin,
            PreferHighPerformanceGpu = instance.PreferHighPerformanceGpu,
            ProcessPriority = instance.ProcessPriority,
            LockedSettings = InstanceLockKinds.Normalize(instance.LockedSettings)
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(payload, Options);

        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(json, 0, json.Length);
        }

        return Prefix + Convert.ToBase64String(buffer.ToArray());
    }

    /// <summary>解析分享码；失败时 <paramref name="error"/> 是可直接展示给用户的原因。</summary>
    public static bool TryDecode(string? text, out InstanceSharePayload? payload, out string error)
    {
        payload = null;
        error = string.Empty;

        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            error = Loc.T("请先粘贴分享码。");
            return false;
        }

        if (!value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            error = Loc.T("分享码格式不正确（应以 HMOL-CFG-V1: 开头）。");
            return false;
        }

        var body = value[Prefix.Length..].Trim();

        try
        {
            var builder = new StringBuilder(body.Length);
            foreach (var ch in body)
            {
                if (!char.IsWhiteSpace(ch)) builder.Append(ch);
            }

            var compressed = Convert.FromBase64String(builder.ToString());

            using var input = new MemoryStream(compressed);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();

            var buffer = new byte[8192];
            int read;

            while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                if (output.Length > MaxJsonBytes)
                {
                    error = Loc.T("分享码内容过大，无法解析。");
                    return false;
                }
            }

            var parsed = JsonSerializer.Deserialize<InstanceSharePayload>(output.ToArray(), Options);
            if (parsed is null)
            {
                error = Loc.T("分享码内容为空或已损坏。");
                return false;
            }

            if (!string.Equals(parsed.Format, FormatName, StringComparison.OrdinalIgnoreCase))
            {
                error = Loc.T("这不是 HMOL 的实例配置分享码。");
                return false;
            }

            if (parsed.Version > CurrentVersion)
            {
                error = Loc.T("分享码来自更新版本的 HMOL，请先升级启动器。");
                return false;
            }

            if (!Enum.IsDefined(typeof(GameKind), parsed.Kind))
            {
                error = Loc.T("分享码里的游戏类型无法识别。");
                return false;
            }

            Normalize(parsed);
            payload = parsed;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException or IOException)
        {
            error = Loc.T("分享码无法解析，可能复制不完整或已损坏。");
            Log.Warn(Loc.F("解析实例配置分享码失败：{0}", ex.Message));
            return false;
        }
    }

    /// <summary>
    /// 用分享码里的配置在指定游戏目录上创建实例：名称冲突时自动加序号；
    /// 创建成功后写入启动选项（管理员 / 独显优先 / 进程优先级）。
    /// </summary>
    public static InstanceResult Import(InstanceSharePayload payload, string gameDir, out string? instanceId)
    {
        instanceId = null;

        if (payload is null) return new InstanceResult(false, Loc.T("分享码内容无效。"));

        var name = UniqueName(payload.Name);

        var result = InstanceManager.Add(name, gameDir, payload.Note, payload.Kind,
            payload.Executable, payload.Versions, payload.IsolationEnabled, payload.Tags);

        if (!result.Success) return result;

        var created = InstanceManager.All.FirstOrDefault(instance =>
            string.Equals(instance.Name, name, StringComparison.OrdinalIgnoreCase));

        if (created is null)
            return new InstanceResult(true, Loc.F("已从分享码导入实例「{0}」。", name));

        instanceId = created.Id;

        var options = InstanceManager.UpdateLaunchOptions(created.Id, payload.RunAsAdmin,
            payload.PreferHighPerformanceGpu, payload.ProcessPriority);

        if (!options.Success)
            Log.Warn(Loc.F("写入分享配置的启动选项失败：{0}", options.Message));

        var locked = InstanceLockKinds.Normalize(payload.LockedSettings);
        if (locked.Count > 0)
        {
            created.LockedSettings = locked;
            InstanceStore.Upsert(created);
            Log.Info(Loc.F("导入的实例「{0}」带有锁定设置：{1}", name, string.Join(",", locked)));
        }

        Log.Info(Loc.F("已从配置分享码导入实例「{0}」（{1}）", name, GameKinds.DisplayName(created.Kind)));
        var lockNote = locked.Count == 0
            ? string.Empty
            : Loc.F("\n该实例已锁定设置：{0}（无法在本机关闭）", InstanceLockKinds.Describe(locked));
        return new InstanceResult(true, Loc.F("已从分享码导入实例「{0}」。", name) + lockNote);
    }

    /// <summary>分享出去时不带本机绝对路径：绝对路径收成文件名，对方选择自己的目录后仍可自动解析。</summary>
    private static string ShareExecutable(string? executable)
    {
        var value = (executable ?? string.Empty).Trim();
        if (value.Length == 0) return string.Empty;

        try
        {
            return Path.IsPathRooted(value) ? Path.GetFileName(value) : value;
        }
        catch
        {
            return value;
        }
    }

    private static void Normalize(InstanceSharePayload payload)
    {
        payload.Name = (payload.Name ?? string.Empty).Trim();
        payload.Note = (payload.Note ?? string.Empty).Trim();
        payload.Executable = ShareExecutable(payload.Executable);
        payload.ProcessPriority = Launch.LaunchOptionsService.NormalizePriority(payload.ProcessPriority);

        payload.Tags = GameInstance.ParseTags(string.Join("、", payload.Tags ?? []));
        payload.LockedSettings = InstanceLockKinds.Normalize(payload.LockedSettings);

        payload.Versions = (payload.Versions ?? [])
            .Where(version => version is not null && !string.IsNullOrWhiteSpace(version.Executable))
            .Select(version => new InstanceVersion
            {
                Name = (version.Name ?? string.Empty).Trim(),
                Executable = ShareExecutable(version.Executable)
            })
            .ToList();
    }

    private static string UniqueName(string? original)
    {
        var name = (original ?? string.Empty).Trim();
        if (name.Length == 0) name = Loc.T("导入的实例");

        if (!InstanceManager.All.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            return name;

        for (var i = 2; i <= 100; i++)
        {
            var candidate = $"{name} ({i})";
            if (!InstanceManager.All.Any(item => string.Equals(item.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        return $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}";
    }
}
