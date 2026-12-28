using System.Windows.Threading;
using HMOL.App.Theme;
using HMOL.Core.App;

namespace HMOL.App.Services;

/// <summary>
/// 按时间段自动切换明暗主题：每 30 秒检查一次，到点用临时主题切换（不覆盖设置里用户手动选的明暗偏好）；
/// 关闭定时后恢复原来手动选择（或跟随系统）的主题。
/// </summary>
internal static class ThemeScheduleService
{
    private static DispatcherTimer? _timer;
    private static bool _applied;

    /// <summary>启动定时检查（程序启动时调用一次）。</summary>
    public static void Start()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += (_, _) => Apply();
        }

        Apply();
    }

    /// <summary>停止定时器（退出时调用）。</summary>
    public static void Stop() => _timer?.Stop();

    /// <summary>设置页改了开关或时段后立即按最新设置应用一次。</summary>
    public static void Refresh() => Apply();

    private static void Apply()
    {
        var settings = SettingsStore.Current;

        if (!settings.AutoThemeScheduleEnabled)
        {
            _timer?.Stop();

            if (_applied)
            {
                _applied = false;
                ThemeService.SetTheme(settings.ThemeMode, settings.Accent, persist: false);
            }

            return;
        }

        if (_timer is { IsEnabled: false }) _timer.Start();

        var desired = ThemeSchedule.ShouldBeDark(DateTime.Now, settings.AutoThemeDayStart, settings.AutoThemeNightStart)
            ? ThemeMode.Dark
            : ThemeMode.Light;

        if (_applied && ThemeService.Mode == desired && ThemeService.Accent == settings.Accent) return;

        _applied = true;
        ThemeService.SetTheme(desired, settings.Accent, persist: false);
    }
}
