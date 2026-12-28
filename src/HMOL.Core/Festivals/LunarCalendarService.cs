using System.Globalization;

namespace HMOL.Core.Festivals;

/// <summary>某一天对应的农历 / 节气 / 节日信息。</summary>
public sealed record LunarDayInfo(
    string LunarFullText,
    string LunarDayText,
    string? SolarTerm,
    string? FestivalName)
{
    /// <summary>日历格子里优先显示的文字：节日当天 &gt; 节气当天 &gt; 农历日。</summary>
    public string CellText => FestivalName ?? SolarTerm ?? LunarDayText;
}

/// <summary>
/// 农历与二十四节气：农历由 <see cref="ChineseLunisolarCalendar"/> 换算，
/// 节气用常用的分钟偏移公式计算（以北京时间 1900-01-06 02:05 为基准，1900-2100 年内误差不超过一天）。
/// 只做展示，不参与节日装饰判定（那部分由 <see cref="FestivalCalendar"/> 负责）。
/// </summary>
public static class LunarCalendarService
{
    private static readonly ChineseLunisolarCalendar Lunar = new();

    private static readonly string[] MonthNames =
        ["正", "二", "三", "四", "五", "六", "七", "八", "九", "十", "冬", "腊"];

    private static readonly string[] DayNames =
    [
        "初一", "初二", "初三", "初四", "初五", "初六", "初七", "初八", "初九", "初十",
        "十一", "十二", "十三", "十四", "十五", "十六", "十七", "十八", "十九", "二十",
        "廿一", "廿二", "廿三", "廿四", "廿五", "廿六", "廿七", "廿八", "廿九", "三十"
    ];

    private static readonly string[] SolarTermNames =
    [
        "小寒", "大寒", "立春", "雨水", "惊蛰", "春分", "清明", "谷雨",
        "立夏", "小满", "芒种", "夏至", "小暑", "大暑", "立秋", "处暑",
        "白露", "秋分", "寒露", "霜降", "立冬", "小雪", "大雪", "冬至"
    ];

    /// <summary>各节气相对基准时刻的分钟偏移。</summary>
    private static readonly int[] SolarTermMinutes =
    [
        0, 21208, 42467, 63836, 85337, 107014, 128867, 150921,
        173149, 195551, 218072, 240693, 263343, 285989, 308563, 331033,
        353350, 375494, 397447, 419210, 440795, 462224, 483532, 504758
    ];

    private static readonly DateTime SolarTermBase = new(1900, 1, 6, 2, 5, 0);

    /// <summary>取指定日期的农历、节气与节日名称。</summary>
    public static LunarDayInfo Describe(DateTime date)
    {
        var day = date.Date;
        var (full, shortDay) = LunarOf(day);
        return new LunarDayInfo(full, shortDay, SolarTermOf(day), FestivalCalendar.FestivalNameOn(day));
    }

    /// <summary>农历月日，例如「冬月初八」「闰六月初一」。</summary>
    public static (string FullText, string DayText) LunarOf(DateTime date)
    {
        var day = date.Date;

        if (day < Lunar.MinSupportedDateTime.Date || day > Lunar.MaxSupportedDateTime.Date)
            return (string.Empty, string.Empty);

        try
        {
            lock (Lunar)
            {
                var lunarYear = Lunar.GetYear(day);
                var rawMonth = Lunar.GetMonth(day);
                var leapMonth = Lunar.GetLeapMonth(lunarYear);

                var isLeap = leapMonth != 0 && rawMonth == leapMonth;
                var month = leapMonth != 0 && rawMonth > leapMonth ? rawMonth - 1 : rawMonth;
                var lunarDay = Lunar.GetDayOfMonth(day);

                if (month < 1 || month > 12) return (string.Empty, string.Empty);

                var dayText = DayNames[Math.Clamp(lunarDay, 1, 30) - 1];
                var monthText = (isLeap ? "闰" : string.Empty) + MonthNames[month - 1] + "月";

                return (monthText + dayText, dayText);
            }
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>指定日期正好是某个节气当天时返回节气名，否则返回 null。</summary>
    public static string? SolarTermOf(DateTime date)
    {
        var day = date.Date;
        var year = day.Year;
        if (year < 1900 || year > 2100) return null;

        for (var i = 0; i < SolarTermNames.Length; i++)
        {
            var moment = SolarTermBase.AddMilliseconds(31556925974.7 * (year - 1900) + SolarTermMinutes[i] * 60000.0);
            if (moment.Date == day) return SolarTermNames[i];
        }

        return null;
    }
}
