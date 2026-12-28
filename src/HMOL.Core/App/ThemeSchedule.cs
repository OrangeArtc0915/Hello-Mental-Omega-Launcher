namespace HMOL.Core.App;

/// <summary>
/// 按时间段自动切换明暗主题的时间计算。
/// <c>dayStart</c> 是切到浅色的时刻，<c>nightStart</c> 是切到深色的时刻（HH:mm）。
/// </summary>
public static class ThemeSchedule
{
    public const string DefaultDayStart = "07:00";

    public const string DefaultNightStart = "19:00";

    /// <summary>解析 <c>HH:mm</c>（也接受 <c>H:mm</c>）成从零点开始的分钟数。</summary>
    public static bool TryParseTime(string? text, out int minutes)
    {
        minutes = 0;

        var value = (text ?? string.Empty).Trim().Replace('：', ':');
        var parts = value.Split(':');
        if (parts.Length != 2) return false;

        if (!int.TryParse(parts[0], out var hour) || !int.TryParse(parts[1], out var minute)) return false;
        if (hour is < 0 or > 23 || minute is < 0 or > 59) return false;

        minutes = hour * 60 + minute;
        return true;
    }

    /// <summary>把用户输入规整成 <c>HH:mm</c>；解析失败时退回 <paramref name="fallback"/>。</summary>
    public static string NormalizeTime(string? text, string fallback)
        => TryParseTime(text, out var minutes)
            ? $"{minutes / 60:00}:{minutes % 60:00}"
            : TryParseTime(fallback, out var back) ? $"{back / 60:00}:{back % 60:00}" : DefaultDayStart;

    /// <summary>当前时刻是否应使用深色主题。</summary>
    public static bool ShouldBeDark(DateTime now, string? dayStart, string? nightStart)
    {
        if (!TryParseTime(dayStart, out var day)) day = 7 * 60;
        if (!TryParseTime(nightStart, out var night)) night = 19 * 60;

        // 两个时刻相同视为不自动切换，保持浅色
        if (night == day) return false;

        var current = now.Hour * 60 + now.Minute;

        // 正常的「白天 → 夜晚」时段：夜间跨过零点；反过来则是只有中间那段时间用深色
        return night > day
            ? current >= night || current < day
            : current >= night && current < day;
    }
}
