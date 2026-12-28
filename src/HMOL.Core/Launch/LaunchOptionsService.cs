using System.Diagnostics;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using Microsoft.Win32;

namespace HMOL.Core.Launch;

/// <summary>
/// Windows 层面的启动兼容性设置：显卡偏好、进程优先级。
/// 红警 / MO 自身不解析通用的启动器参数，这里只做操作系统确实支持的通用项。
/// </summary>
public static class LaunchOptionsService
{
    private const string GpuPreferencesKey = @"Software\Microsoft\DirectX\UserGpuPreferences";

    /// <summary>把主程序的 Windows 图形首选项设为「高性能」（或移除该项恢复系统默认）。</summary>
    public static void ApplyGpuPreference(string executablePath, bool preferHighPerformance)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(GpuPreferencesKey);
            if (key is null) return;

            if (preferHighPerformance)
            {
                key.SetValue(executablePath, "GpuPreference=2;", RegistryValueKind.String);
                Log.Info(Loc.F("已为游戏主程序设置独显优先：{0}", executablePath));
            }
            else if (key.GetValue(executablePath) is string value &&
                     value.Contains("GpuPreference=2", StringComparison.OrdinalIgnoreCase))
            {
                key.DeleteValue(executablePath, throwOnMissingValue: false);
                Log.Info(Loc.F("已恢复游戏主程序的默认显卡偏好：{0}", executablePath));
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("设置显卡偏好失败：{0}", ex.Message));
        }
    }

    /// <summary>解析优先级名称；无法识别时回退普通优先级。</summary>
    public static ProcessPriorityClass ParsePriority(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "high" => ProcessPriorityClass.High,
            "abovenormal" => ProcessPriorityClass.AboveNormal,
            "belownormal" => ProcessPriorityClass.BelowNormal,
            "idle" => ProcessPriorityClass.Idle,
            _ => ProcessPriorityClass.Normal
        };

    /// <summary>启动后尝试设置进程优先级；失败只记日志，不影响游戏运行。</summary>
    public static void ApplyPriority(Process process, string? priority)
    {
        try
        {
            var target = ParsePriority(priority);
            if (target == ProcessPriorityClass.Normal) return;

            process.PriorityClass = target;
            Log.Info(Loc.F("已设置游戏进程优先级：{0}", target));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("设置游戏进程优先级失败：{0}", ex.Message));
        }
    }

    public static string NormalizePriority(string? value)
        => ParsePriority(value) switch
        {
            ProcessPriorityClass.High => "High",
            ProcessPriorityClass.AboveNormal => "AboveNormal",
            ProcessPriorityClass.BelowNormal => "BelowNormal",
            ProcessPriorityClass.Idle => "Idle",
            _ => "Normal"
        };
}
