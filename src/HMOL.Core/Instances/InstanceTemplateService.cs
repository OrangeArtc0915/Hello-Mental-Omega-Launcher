using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.App;
using HMOL.Core.Games;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.Core.Instances;

/// <summary>
/// 实例配置模板：一套可复用的实例默认配置（游戏类型、版本隔离、启动选项、标签与备注）。
/// 内置 6 套模板覆盖心灵终结 / 尤里的复仇 / 红警2 原版，也可以把当前实例保存成自定义模板、
/// 导出成 JSON 文件或从文件导入。
/// </summary>
public sealed class InstanceTemplate
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public GameKind Kind { get; set; } = GameKind.MentalOmega;

    public bool IsolationEnabled { get; set; }

    public bool RunAsAdmin { get; set; }

    public bool PreferHighPerformanceGpu { get; set; }

    public string ProcessPriority { get; set; } = "Normal";

    public List<string> Tags { get; set; } = [];

    public string Note { get; set; } = string.Empty;

    /// <summary>内置模板不落盘，由代码生成。</summary>
    [JsonIgnore]
    public bool BuiltIn { get; set; }

    [JsonIgnore]
    public string SourceLabel => BuiltIn ? Loc.T("内置") : Loc.T("自定义");

    public InstanceTemplate Clone() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        Kind = Kind,
        IsolationEnabled = IsolationEnabled,
        RunAsAdmin = RunAsAdmin,
        PreferHighPerformanceGpu = PreferHighPerformanceGpu,
        ProcessPriority = ProcessPriority,
        Tags = Tags.ToList(),
        Note = Note,
        BuiltIn = BuiltIn
    };
}

/// <summary>模板服务的返回结果。</summary>
public sealed record TemplateResult(bool Success, InstanceTemplate? Template, string Message)
{
    public static TemplateResult Fail(string message) => new(false, null, message);
}

/// <summary>
/// 实例模板服务：内置模板 + <c>Data\templates\&lt;id&gt;.json</c> 里的自定义模板。
/// 套用模板到已有实例会更新游戏类型、版本隔离开关与启动选项，并把模板标签合并进实例标签；
/// 不会修改实例名称、目录与已有备注。
/// </summary>
public static class InstanceTemplateService
{
    public const string FormatName = "hmol-instance-template";

    private const int MaxNameLength = 40;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class TemplateFile
    {
        public string Format { get; set; } = FormatName;

        public int Version { get; set; } = 1;

        public InstanceTemplate? Template { get; set; }
    }

    /// <summary>全部模板：先内置（固定顺序），再按名称排序的自定义模板。</summary>
    public static IReadOnlyList<InstanceTemplate> All()
    {
        var result = BuiltIns();
        result.AddRange(Custom());
        return result;
    }

    public static InstanceTemplate? Find(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : All().FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>内置模板，按游戏类型各一套标准 / 版本隔离。</summary>
    private static List<InstanceTemplate> BuiltIns() =>
    [
        new InstanceTemplate
        {
            Id = "builtin-mo-standard",
            Name = Loc.T("心灵终结 · 标准"),
            Description = Loc.T("面向心灵终结 3.3.x：按心灵终结主程序启动，不开启版本隔离，存档与配置直接写在游戏目录。"),
            Kind = GameKind.MentalOmega,
            Tags = [Loc.T("心灵终结")],
            BuiltIn = true
        },
        new InstanceTemplate
        {
            Id = "builtin-mo-isolated",
            Name = Loc.T("心灵终结 · 版本隔离"),
            Description = Loc.T("为心灵终结开启版本隔离：存档、配置、地图与已安装包都独立，适合多实例与包层管理。"),
            Kind = GameKind.MentalOmega,
            IsolationEnabled = true,
            Tags = [Loc.T("心灵终结")],
            BuiltIn = true
        },
        new InstanceTemplate
        {
            Id = "builtin-yr-standard",
            Name = Loc.T("尤里的复仇 · 标准"),
            Description = Loc.T("面向原版尤里的复仇（gamemd.exe / ra2md.exe）：不开启版本隔离，存档与配置直接写在游戏目录。"),
            Kind = GameKind.YurisRevenge,
            Tags = [Loc.T("尤里的复仇")],
            BuiltIn = true
        },
        new InstanceTemplate
        {
            Id = "builtin-yr-isolated",
            Name = Loc.T("尤里的复仇 · 版本隔离"),
            Description = Loc.T("为尤里的复仇开启版本隔离：多个实例可共用同一份游戏本体，存档与配置互不影响。"),
            Kind = GameKind.YurisRevenge,
            IsolationEnabled = true,
            Tags = [Loc.T("尤里的复仇")],
            BuiltIn = true
        },
        new InstanceTemplate
        {
            Id = "builtin-ra2-standard",
            Name = Loc.T("红警2 原版 · 标准"),
            Description = Loc.T("面向红色警戒2 原版（game.exe / ra2.exe）：不开启版本隔离，存档与配置直接写在游戏目录。"),
            Kind = GameKind.OriginalRa2,
            Tags = [Loc.T("红警2")],
            BuiltIn = true
        },
        new InstanceTemplate
        {
            Id = "builtin-ra2-isolated",
            Name = Loc.T("红警2 原版 · 版本隔离"),
            Description = Loc.T("为红警2 原版开启版本隔离：多个实例可共用同一份游戏本体，存档与配置互不影响。"),
            Kind = GameKind.OriginalRa2,
            IsolationEnabled = true,
            Tags = [Loc.T("红警2")],
            BuiltIn = true
        }
    ];

    private static List<InstanceTemplate> Custom()
    {
        var result = new List<InstanceTemplate>();

        try
        {
            if (!Directory.Exists(Paths.Templates)) return result;

            foreach (var file in Directory.EnumerateFiles(Paths.Templates, "*.json"))
            {
                try
                {
                    var template = JsonSerializer.Deserialize<InstanceTemplate>(File.ReadAllText(file), Options);
                    if (template is null || string.IsNullOrWhiteSpace(template.Name)) continue;

                    template.BuiltIn = false;
                    if (string.IsNullOrWhiteSpace(template.Id)) template.Id = Path.GetFileNameWithoutExtension(file);
                    template.Tags = GameInstance.ParseTags(string.Join("、", template.Tags ?? []));
                    template.ProcessPriority = Launch.LaunchOptionsService.NormalizePriority(template.ProcessPriority);
                    result.Add(template);
                }
                catch (Exception ex)
                {
                    Log.Warn(Loc.F("读取自定义模板失败：{0}（{1}）", file, ex.Message));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("列举自定义模板失败：{0}", ex.Message));
        }

        return result.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>把当前实例的配置另存为自定义模板。</summary>
    public static TemplateResult CreateFromInstance(GameInstance instance, string name, string? description = null)
    {
        if (instance is null) return TemplateResult.Fail(Loc.T("实例不存在"));

        var template = new InstanceTemplate
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(description)
                ? Loc.F("来自实例「{0}」的自定义模板。", instance.Name)
                : description!.Trim(),
            Kind = instance.Kind,
            IsolationEnabled = instance.IsolationEnabled,
            RunAsAdmin = instance.RunAsAdmin,
            PreferHighPerformanceGpu = instance.PreferHighPerformanceGpu,
            ProcessPriority = instance.ProcessPriority,
            Tags = instance.Tags.ToList(),
            Note = instance.Note
        };

        return Save(template);
    }

    /// <summary>保存一个新自定义模板；名称必填且不能与现有模板重名。</summary>
    public static TemplateResult Save(InstanceTemplate template)
    {
        if (template is null) return TemplateResult.Fail(Loc.T("模板内容无效。"));

        var name = (template.Name ?? string.Empty).Trim();
        if (name.Length == 0) return TemplateResult.Fail(Loc.T("请填写模板名称。"));
        if (name.Length > MaxNameLength) return TemplateResult.Fail(Loc.F("模板名称不能超过 {0} 个字符。", MaxNameLength));

        if (All().Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            return TemplateResult.Fail(Loc.F("已有同名模板「{0}」，请换一个名称。", name));

        var copy = template.Clone();
        copy.Name = name;
        copy.BuiltIn = false;
        copy.Description = (copy.Description ?? string.Empty).Trim();
        copy.Tags = GameInstance.ParseTags(string.Join("、", copy.Tags ?? []));
        copy.ProcessPriority = Launch.LaunchOptionsService.NormalizePriority(copy.ProcessPriority);
        copy.Note = (copy.Note ?? string.Empty).Trim();
        copy.Id = NewId();

        try
        {
            Directory.CreateDirectory(Paths.Templates);
            var path = TemplatePath(copy.Id);
            if (path.Length == 0) return TemplateResult.Fail(Loc.T("模板标识不合法。"));

            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(copy, Options));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            Log.Info(Loc.F("已保存自定义模板「{0}」", copy.Name));
            return new TemplateResult(true, copy, Loc.F("已保存模板「{0}」。", copy.Name));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("保存自定义模板失败：{0}", name), ex);
            return TemplateResult.Fail(Loc.F("保存模板失败：{0}", ex.Message));
        }
    }

    /// <summary>删除自定义模板；内置模板不能删除。</summary>
    public static (bool Success, string Message) Delete(string? id)
    {
        var template = Find(id);
        if (template is null) return (false, Loc.T("模板不存在。"));
        if (template.BuiltIn) return (false, Loc.T("内置模板不能删除。"));

        try
        {
            var path = TemplatePath(template.Id);
            if (path.Length == 0 || !File.Exists(path)) return (false, Loc.T("模板文件不存在。"));

            File.Delete(path);
            Log.Info(Loc.F("已删除自定义模板「{0}」", template.Name));
            return (true, Loc.F("已删除模板「{0}」。", template.Name));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("删除自定义模板失败：{0}", template.Name), ex);
            return (false, Loc.F("删除模板失败：{0}", ex.Message));
        }
    }

    /// <summary>把模板导出成一个 JSON 文件，方便发给别人或备份。</summary>
    public static (bool Success, string Message) Export(InstanceTemplate template, string targetFile)
    {
        if (template is null) return (false, Loc.T("模板不存在。"));
        if (string.IsNullOrWhiteSpace(targetFile)) return (false, Loc.T("导出路径不能为空。"));

        try
        {
            var directory = Path.GetDirectoryName(targetFile);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var wrapper = new TemplateFile { Template = template.Clone() };
            var temp = targetFile + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(wrapper, Options));
                File.Move(temp, targetFile, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            Log.Info(Loc.F("已导出实例模板「{0}」→ {1}", template.Name, targetFile));
            return (true, Loc.F("已导出模板「{0}」。", template.Name));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导出实例模板失败：{0}", template.Name), ex);
            return (false, Loc.F("导出模板失败：{0}", ex.Message));
        }
    }

    /// <summary>从 JSON 文件导入模板并保存为自定义模板（同名自动加序号）。</summary>
    public static TemplateResult Import(string sourceFile)
    {
        if (string.IsNullOrWhiteSpace(sourceFile) || !File.Exists(sourceFile))
            return TemplateResult.Fail(Loc.T("导入文件不存在。"));

        try
        {
            var json = File.ReadAllText(sourceFile);
            InstanceTemplate? parsed = null;

            try
            {
                parsed = JsonSerializer.Deserialize<TemplateFile>(json, Options)?.Template;
            }
            catch
            {
                // 也兼容直接存成模板对象的 JSON
            }

            if (parsed is null)
            {
                try { parsed = JsonSerializer.Deserialize<InstanceTemplate>(json, Options); }
                catch { parsed = null; }
            }

            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Name))
                return TemplateResult.Fail(Loc.T("文件里没有可导入的实例模板。"));

            if (!Enum.IsDefined(typeof(GameKind), parsed.Kind))
                return TemplateResult.Fail(Loc.T("模板里的游戏类型无法识别。"));

            parsed.Id = string.Empty;
            parsed.Name = UniqueName(parsed.Name.Trim());
            parsed.BuiltIn = false;

            return Save(parsed);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入实例模板失败：{0}", sourceFile), ex);
            return TemplateResult.Fail(Loc.F("导入模板失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 把模板套用到已有实例：更新游戏类型、版本隔离开关、启动选项，并合并标签；
    /// 不改实例名称、目录与已有备注（备注只在实例备注为空时补上模板备注）。
    /// </summary>
    public static InstanceResult ApplyToInstance(InstanceTemplate template, GameInstance instance)
    {
        if (template is null || instance is null)
            return new InstanceResult(false, Loc.T("模板或实例无效。"));

        if (!GameLocator.IsGameDirectory(instance.GameDir, template.Kind, instance.Executable))
            return new InstanceResult(false,
                Loc.F("当前游戏目录不符合模板类型「{0}」的要求，未套用。", GameKinds.DisplayName(template.Kind)));

        var mergedTags = GameInstance.ParseTags(string.Join("、",
            instance.Tags.Concat(template.Tags ?? [])));

        var update = InstanceManager.Update(instance.Id, newKind: template.Kind,
            newIsolationEnabled: template.IsolationEnabled, newTags: mergedTags);

        if (!update.Success) return update;

        var noteToApply = string.IsNullOrWhiteSpace(instance.Note) && !string.IsNullOrWhiteSpace(template.Note)
            ? template.Note
            : null;

        if (noteToApply is not null)
        {
            var noteResult = InstanceManager.Update(instance.Id, newNote: noteToApply);
            if (!noteResult.Success) Log.Warn(Loc.F("套用模板备注失败：{0}", noteResult.Message));
        }

        var options = InstanceManager.UpdateLaunchOptions(instance.Id, template.RunAsAdmin,
            template.PreferHighPerformanceGpu, template.ProcessPriority);

        if (!options.Success) return options;

        Log.Info(Loc.F("已把模板「{0}」套用到实例「{1}」", template.Name, instance.Name));
        return new InstanceResult(true, Loc.F("已把模板「{0}」套用到实例「{1}」。", template.Name, instance.Name));
    }

    private static string UniqueName(string name)
    {
        if (!All().Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            return name;

        for (var i = 2; i <= 100; i++)
        {
            var candidate = $"{name} ({i})";
            if (!All().Any(item => string.Equals(item.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        return $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}";
    }

    private static string NewId()
        => $"tpl_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";

    private static string TemplatePath(string id)
    {
        var safe = PathGuard.SanitizeFileName(id);
        return safe.Length == 0 ? string.Empty : Path.Combine(Paths.Templates, safe + ".json");
    }
}
