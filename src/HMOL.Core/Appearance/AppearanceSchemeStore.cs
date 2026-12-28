using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using HMOL.Core.App;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.Core.Appearance;

/// <summary>
/// 一套可复用的外观方案：明暗模式、强调色、字体、圆角、透明、缩放与动效。
/// 存在 <c>Data\appearances\&lt;id&gt;.json</c>，可套用、删除与导入导出。
/// </summary>
public sealed class AppearanceScheme
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public ThemeMode ThemeMode { get; set; } = ThemeMode.System;

    public AccentTheme Accent { get; set; } = AccentTheme.Default;

    public string CustomAccentColor { get; set; } = string.Empty;

    public string AppFontFamily { get; set; } = string.Empty;

    public double CornerRadiusScale { get; set; } = 1.0;

    public bool AnimationsEnabled { get; set; } = true;

    public double AnimationSpeed { get; set; } = 1.0;

    public double WindowOpacity { get; set; } = 1.0;

    public double UiScale { get; set; } = 1.0;

    public double SurfaceOpacity { get; set; } = 1.0;

    [JsonIgnore]
    public bool BuiltIn { get; set; }

    [JsonIgnore]
    public string SourceLabel => BuiltIn ? Loc.T("内置") : Loc.T("自定义");

    public AppearanceScheme Clone() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        ThemeMode = ThemeMode,
        Accent = Accent,
        CustomAccentColor = CustomAccentColor,
        AppFontFamily = AppFontFamily,
        CornerRadiusScale = CornerRadiusScale,
        AnimationsEnabled = AnimationsEnabled,
        AnimationSpeed = AnimationSpeed,
        WindowOpacity = WindowOpacity,
        UiScale = UiScale,
        SurfaceOpacity = SurfaceOpacity,
        BuiltIn = BuiltIn
    };

    /// <summary>把越界或非法的字段收回到设置允许的范围。</summary>
    public void Normalize()
    {
        if (!Enum.IsDefined(ThemeMode)) ThemeMode = ThemeMode.System;
        if (!Enum.IsDefined(Accent)) Accent = AccentTheme.Default;

        CustomAccentColor = (CustomAccentColor ?? string.Empty).Trim();
        AppFontFamily = (AppFontFamily ?? string.Empty).Trim();
        Description = (Description ?? string.Empty).Trim();

        CornerRadiusScale = double.IsFinite(CornerRadiusScale) ? Math.Clamp(CornerRadiusScale, 0.5, 1.6) : 1.0;
        AnimationSpeed = double.IsFinite(AnimationSpeed) ? Math.Clamp(AnimationSpeed, 0.5, 2.0) : 1.0;
        WindowOpacity = double.IsFinite(WindowOpacity)
            ? Math.Clamp(WindowOpacity, Settings.MinWindowOpacity, Settings.MaxWindowOpacity)
            : Settings.MaxWindowOpacity;
        UiScale = double.IsFinite(UiScale) ? Math.Clamp(UiScale, Settings.MinUiScale, Settings.MaxUiScale) : 1.0;
        SurfaceOpacity = double.IsFinite(SurfaceOpacity)
            ? Math.Clamp(SurfaceOpacity, Settings.MinSurfaceOpacity, Settings.MaxSurfaceOpacity)
            : Settings.MaxSurfaceOpacity;
    }
}

/// <summary>外观方案操作的返回。</summary>
public sealed record AppearanceSchemeResult(bool Success, AppearanceScheme? Scheme, string Message)
{
    public static AppearanceSchemeResult Fail(string message) => new(false, null, message);
}

/// <summary>
/// 外观方案存储：内置 4 套推荐方案 + <c>Data\appearances\&lt;id&gt;.json</c> 里的自定义方案。
/// 套用只改外观相关设置，不动主题以外的性能、背景、小组件等设置。
/// </summary>
public static class AppearanceSchemeStore
{
    public const string FormatName = "hmol-appearance-scheme";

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

    private sealed class SchemeFile
    {
        public string Format { get; set; } = FormatName;

        public int Version { get; set; } = 1;

        public AppearanceScheme? Scheme { get; set; }
    }

    /// <summary>全部方案：先内置（固定顺序），再按名称排序的自定义方案。</summary>
    public static IReadOnlyList<AppearanceScheme> All()
    {
        var result = BuiltIns();
        result.AddRange(Custom());
        return result;
    }

    public static AppearanceScheme? Find(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : All().FirstOrDefault(scheme => string.Equals(scheme.Id, id, StringComparison.OrdinalIgnoreCase));

    private static List<AppearanceScheme> BuiltIns() =>
    [
        new AppearanceScheme
        {
            Id = "builtin-classic-dark",
            Name = Loc.T("经典深蓝"),
            Description = Loc.T("深色模式 + 默认深蓝强调色 + 标准圆角，稳重耐看。"),
            ThemeMode = ThemeMode.Dark,
            Accent = AccentTheme.Default,
            BuiltIn = true
        },
        new AppearanceScheme
        {
            Id = "builtin-fresh-light",
            Name = Loc.T("清新浅蓝"),
            Description = Loc.T("浅色模式 + 湖蓝强调色 + 标准圆角，明亮清爽。"),
            ThemeMode = ThemeMode.Light,
            Accent = AccentTheme.Blue,
            BuiltIn = true
        },
        new AppearanceScheme
        {
            Id = "builtin-sakura-light",
            Name = Loc.T("樱花浅色"),
            Description = Loc.T("浅色模式 + 樱霞强调色 + 更圆润的卡片，柔和可爱。"),
            ThemeMode = ThemeMode.Light,
            Accent = AccentTheme.Sakura,
            CornerRadiusScale = 1.15,
            BuiltIn = true
        },
        new AppearanceScheme
        {
            Id = "builtin-geek-dark",
            Name = Loc.T("极客暗夜"),
            Description = Loc.T("深色模式 + 夜东京强调色 + 更方正的卡片，紧凑利落。"),
            ThemeMode = ThemeMode.Dark,
            Accent = AccentTheme.TokyoNight,
            CornerRadiusScale = 0.85,
            BuiltIn = true
        }
    ];

    private static List<AppearanceScheme> Custom()
    {
        var result = new List<AppearanceScheme>();

        try
        {
            if (!Directory.Exists(Paths.AppearanceSchemes)) return result;

            foreach (var file in Directory.EnumerateFiles(Paths.AppearanceSchemes, "*.json"))
            {
                try
                {
                    var scheme = JsonSerializer.Deserialize<AppearanceScheme>(File.ReadAllText(file), Options);
                    if (scheme is null || string.IsNullOrWhiteSpace(scheme.Name)) continue;

                    scheme.BuiltIn = false;
                    if (string.IsNullOrWhiteSpace(scheme.Id)) scheme.Id = Path.GetFileNameWithoutExtension(file);
                    scheme.Normalize();
                    result.Add(scheme);
                }
                catch (Exception ex)
                {
                    Log.Warn(Loc.F("读取外观方案失败：{0}（{1}）", file, ex.Message));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("列举外观方案失败：{0}", ex.Message));
        }

        return result.OrderBy(scheme => scheme.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>把当前外观设置保存成命名方案。</summary>
    public static AppearanceSchemeResult CaptureCurrent(string name, string? description = null)
    {
        var settings = SettingsStore.Current;

        var scheme = new AppearanceScheme
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(description) ? Loc.T("保存自当前外观设置。") : description!.Trim(),
            ThemeMode = settings.ThemeMode,
            Accent = settings.Accent,
            CustomAccentColor = settings.CustomAccentColor,
            AppFontFamily = settings.AppFontFamily,
            CornerRadiusScale = settings.CornerRadiusScale,
            AnimationsEnabled = settings.AnimationsEnabled,
            AnimationSpeed = settings.AnimationSpeed,
            WindowOpacity = settings.WindowOpacity,
            UiScale = settings.UiScale,
            SurfaceOpacity = settings.SurfaceOpacity
        };

        return Save(scheme);
    }

    /// <summary>保存一个新自定义方案；名称必填且不能与现有方案重名。</summary>
    public static AppearanceSchemeResult Save(AppearanceScheme scheme)
    {
        if (scheme is null) return AppearanceSchemeResult.Fail(Loc.T("方案内容无效。"));

        var name = (scheme.Name ?? string.Empty).Trim();
        if (name.Length == 0) return AppearanceSchemeResult.Fail(Loc.T("请填写方案名称。"));
        if (name.Length > MaxNameLength) return AppearanceSchemeResult.Fail(Loc.F("方案名称不能超过 {0} 个字符。", MaxNameLength));

        if (All().Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            return AppearanceSchemeResult.Fail(Loc.F("已有同名方案「{0}」，请换一个名称。", name));

        var copy = scheme.Clone();
        copy.Name = name;
        copy.BuiltIn = false;
        copy.Normalize();
        copy.Id = NewId();

        try
        {
            Directory.CreateDirectory(Paths.AppearanceSchemes);
            var path = SchemePath(copy.Id);
            if (path.Length == 0) return AppearanceSchemeResult.Fail(Loc.T("方案标识不合法。"));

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

            Log.Info(Loc.F("已保存外观方案「{0}」", copy.Name));
            return new AppearanceSchemeResult(true, copy, Loc.F("已保存外观方案「{0}」。", copy.Name));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("保存外观方案失败：{0}", name), ex);
            return AppearanceSchemeResult.Fail(Loc.F("保存方案失败：{0}", ex.Message));
        }
    }

    /// <summary>删除自定义方案；内置方案不可删除。</summary>
    public static (bool Success, string Message) Delete(string? id)
    {
        var scheme = Find(id);
        if (scheme is null) return (false, Loc.T("方案不存在。"));
        if (scheme.BuiltIn) return (false, Loc.T("内置方案不能删除。"));

        try
        {
            var path = SchemePath(scheme.Id);
            if (path.Length == 0 || !File.Exists(path)) return (false, Loc.T("方案文件不存在。"));

            File.Delete(path);
            Log.Info(Loc.F("已删除外观方案「{0}」", scheme.Name));
            return (true, Loc.F("已删除外观方案「{0}」。", scheme.Name));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("删除外观方案失败：{0}", scheme.Name), ex);
            return (false, Loc.F("删除方案失败：{0}", ex.Message));
        }
    }

    /// <summary>把方案导出成 JSON 文件，方便备份或分享。</summary>
    public static (bool Success, string Message) Export(AppearanceScheme scheme, string targetFile)
    {
        if (scheme is null) return (false, Loc.T("方案不存在。"));
        if (string.IsNullOrWhiteSpace(targetFile)) return (false, Loc.T("导出路径不能为空。"));

        try
        {
            var directory = Path.GetDirectoryName(targetFile);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var wrapper = new SchemeFile { Scheme = scheme.Clone() };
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

            Log.Info(Loc.F("已导出外观方案「{0}」→ {1}", scheme.Name, targetFile));
            return (true, Loc.F("已导出外观方案「{0}」。", scheme.Name));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导出外观方案失败：{0}", scheme.Name), ex);
            return (false, Loc.F("导出方案失败：{0}", ex.Message));
        }
    }

    /// <summary>从 JSON 文件导入外观方案并保存为自定义方案（同名自动加序号）。</summary>
    public static AppearanceSchemeResult Import(string sourceFile)
    {
        if (string.IsNullOrWhiteSpace(sourceFile) || !File.Exists(sourceFile))
            return AppearanceSchemeResult.Fail(Loc.T("导入文件不存在。"));

        try
        {
            var json = File.ReadAllText(sourceFile);
            AppearanceScheme? parsed = null;

            try
            {
                parsed = JsonSerializer.Deserialize<SchemeFile>(json, Options)?.Scheme;
            }
            catch
            {
                // 也兼容直接存成方案对象的 JSON
            }

            if (parsed is null)
            {
                try { parsed = JsonSerializer.Deserialize<AppearanceScheme>(json, Options); }
                catch { parsed = null; }
            }

            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Name))
                return AppearanceSchemeResult.Fail(Loc.T("文件里没有可导入的外观方案。"));

            parsed.Id = string.Empty;
            parsed.Name = UniqueName(parsed.Name.Trim());
            parsed.BuiltIn = false;

            return Save(parsed);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入外观方案失败：{0}", sourceFile), ex);
            return AppearanceSchemeResult.Fail(Loc.F("导入方案失败：{0}", ex.Message));
        }
    }

    /// <summary>把方案里的外观字段写进当前设置（不落盘；调用方随后应用主题并保存）。</summary>
    public static void ApplyToSettings(AppearanceScheme scheme)
    {
        if (scheme is null) return;

        scheme.Normalize();
        var settings = SettingsStore.Current;

        settings.ThemeMode = scheme.ThemeMode;
        settings.Accent = scheme.Accent;
        settings.CustomAccentColor = scheme.CustomAccentColor;
        settings.AppFontFamily = scheme.AppFontFamily;
        settings.CornerRadiusScale = scheme.CornerRadiusScale;
        settings.AnimationsEnabled = scheme.AnimationsEnabled;
        settings.AnimationSpeed = scheme.AnimationSpeed;
        settings.WindowOpacity = scheme.WindowOpacity;
        settings.UiScale = scheme.UiScale;
        settings.SurfaceOpacity = scheme.SurfaceOpacity;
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
        => $"scheme_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";

    private static string SchemePath(string id)
    {
        var safe = PathGuard.SanitizeFileName(id);
        return safe.Length == 0 ? string.Empty : Path.Combine(Paths.AppearanceSchemes, safe + ".json");
    }
}
