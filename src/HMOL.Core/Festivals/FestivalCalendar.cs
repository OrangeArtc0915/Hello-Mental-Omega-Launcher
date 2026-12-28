using System.Globalization;

namespace HMOL.Core.Festivals;

/// <summary>节日装饰的动画类型；多个节日复用同一类型，只换配色与密度。</summary>
public enum FestivalDecoration
{
    /// <summary>雪花飘落（冬季 / 圣诞）。</summary>
    Snow,

    /// <summary>灯笼漂浮（春节 / 元宵 / 小年等）。</summary>
    Lantern,

    /// <summary>花瓣飘落（七夕 / 妇女节 / 教师节等）。</summary>
    Petal,

    /// <summary>月亮与闪烁的星星（中秋）。</summary>
    StarMoon,

    /// <summary>五角星飘落（国庆 / 建军节 / 建党节）。</summary>
    StarShower,

    /// <summary>彩带纸屑（元旦 / 劳动节 / 青年节 / 儿童节）。</summary>
    Confetti,

    /// <summary>叶片飘落（端午粽叶 / 重阳秋叶）。</summary>
    Leaf,

    /// <summary>斜雨（清明）。</summary>
    Rain
}

/// <summary>节日日期规则：公历或农历，以及节日前后各展示几天。</summary>
public sealed record FestivalDateRule(bool Lunar, int Month, int Day, int DaysBefore, int DaysAfter);

/// <summary>一个节日装饰的定义。Colors 为粒子配色（十六进制，按顺序取用）。</summary>
public sealed record FestivalDefinition(
    string Key,
    string Name,
    FestivalDecoration Decoration,
    IReadOnlyList<string> Colors,
    FestivalDateRule Rule,
    double Density = 1);

/// <summary>今天命中的节日。<see cref="DayOffset"/> 是实际节日当天相对今天的偏移（0=当天）。</summary>
public sealed record ActiveFestival(FestivalDefinition Definition, DateTime Day, int DayOffset);

/// <summary>
/// 节日日历：按当前日期判断处于哪个节日的展示窗口内，供主窗口的节日装饰层使用。
///
/// <para>
/// 农历日期由 <see cref="ChineseLunisolarCalendar"/> 计算，闰月里的同一天不算节日。
/// 多个节日的展示窗口重叠时（例如 2025 年中秋落在国庆假期里），取离实际节日当天最近的那个，
/// 距离相同时按 <see cref="All"/> 里的先后顺序。没有开关，完全按本机日期自动生效。
/// </para>
/// </summary>
public static class FestivalCalendar
{
    private static readonly ChineseLunisolarCalendar Lunar = new();

    /// <summary>全部节日定义；顺序即重叠时的优先级。</summary>
    public static readonly IReadOnlyList<FestivalDefinition> All =
    [
        // ————— 传统节日（农历）—————
        LunarFestival("spring-festival", "春节", FestivalDecoration.Lantern,
            ["#D9363E", "#F2B84B", "#FF7A7A"], 1, 1, 1, 6),
        LunarFestival("lantern-festival", "元宵节", FestivalDecoration.Lantern,
            ["#E8505B", "#FFD166", "#F7A8B8"], 1, 15, 1, 1),
        GregorianFestival("qingming", "清明节", FestivalDecoration.Rain,
            ["#6FBF9A", "#8FB7C9", "#A8D8B9"], 4, 5, 1, 1),
        LunarFestival("dragon-boat", "端午节", FestivalDecoration.Leaf,
            ["#3E8E5B", "#7CB36A", "#D9B44A"], 5, 5, 1, 1),
        LunarFestival("qixi", "七夕节", FestivalDecoration.Petal,
            ["#F08FB0", "#C77DFF", "#F7C1D4"], 7, 7, 1, 1),
        LunarFestival("ghost-festival", "中元节", FestivalDecoration.Lantern,
            ["#D9A441", "#E8C77A", "#C97B3C"], 7, 15, 1, 1, density: 0.6),
        LunarFestival("mid-autumn", "中秋节", FestivalDecoration.StarMoon,
            ["#F5D67B", "#FFF1C1", "#9AB6E8"], 8, 15, 1, 1),
        LunarFestival("double-ninth", "重阳节", FestivalDecoration.Leaf,
            ["#D9822B", "#E8B04A", "#A84A2A"], 9, 9, 1, 1),
        LunarFestival("laba", "腊八节", FestivalDecoration.Snow,
            ["#EAD7B7", "#D9B982", "#F5E8D0"], 12, 8, 1, 1),
        LunarFestival("little-new-year", "小年", FestivalDecoration.Lantern,
            ["#D9363E", "#F2B84B", "#FF9F43"], 12, 23, 1, 1),
        GregorianFestival("winter-solstice", "冬至", FestivalDecoration.Snow,
            ["#DCE6F2", "#A9C1DD", "#FFFFFF"], 12, 22, 1, 1),

        // ————— 公历节日与纪念日 —————
        GregorianFestival("new-year", "元旦", FestivalDecoration.Confetti,
            ["#F2C14E", "#4F6FD8", "#E8505B"], 1, 1, 1, 1),
        GregorianFestival("valentine", "情人节", FestivalDecoration.Petal,
            ["#F06292", "#F48FB1", "#FFD1DC"], 2, 14, 1, 1),
        GregorianFestival("womens-day", "妇女节", FestivalDecoration.Petal,
            ["#F08FB0", "#E85D8A", "#F7C1D4"], 3, 8, 1, 1),
        GregorianFestival("labor-day", "劳动节", FestivalDecoration.Confetti,
            ["#D9363E", "#F2B84B", "#E8C77A"], 5, 1, 0, 4),
        GregorianFestival("youth-day", "青年节", FestivalDecoration.Confetti,
            ["#F28C28", "#4CAF7D", "#4F8FD8"], 5, 4, 1, 1),
        GregorianFestival("childrens-day", "儿童节", FestivalDecoration.Confetti,
            ["#FF6B6B", "#FFD93D", "#4D96FF", "#6BCB77"], 6, 1, 1, 1),
        GregorianFestival("party-founding", "建党节", FestivalDecoration.StarShower,
            ["#E53935", "#F4C542", "#FF7A7A"], 7, 1, 1, 1),
        GregorianFestival("army-day", "建军节", FestivalDecoration.StarShower,
            ["#D9363E", "#F2B84B", "#E8C77A"], 8, 1, 1, 1),
        GregorianFestival("teachers-day", "教师节", FestivalDecoration.Petal,
            ["#E8A0A8", "#F2C14E", "#D9A441"], 9, 10, 1, 1),
        GregorianFestival("national-day", "国庆节", FestivalDecoration.StarShower,
            ["#E53935", "#FFD166", "#F2B84B"], 10, 1, 0, 6),
        GregorianFestival("halloween", "万圣节", FestivalDecoration.Leaf,
            ["#F28C28", "#8E5BD9", "#3A2E2A"], 10, 31, 1, 1, density: 0.9),
        GregorianFestival("christmas", "圣诞节", FestivalDecoration.Snow,
            ["#F5F9FF", "#D64545", "#3E9E6B"], 12, 25, 1, 1)
    ];

    /// <summary>指定公历日期正好是某个节日当天时返回节日名（只算当天，不含前后展示窗口）；没有返回 null。</summary>
    public static string? FestivalNameOn(DateTime date)
        => All.FirstOrDefault(festival => IsFestivalDay(festival.Rule, date.Date))?.Name;

    /// <summary>
    /// 判断指定日期是否处于某个节日的展示窗口内。没有命中返回 null。
    /// </summary>
    public static ActiveFestival? ActiveOn(DateTime date)
    {
        var today = date.Date;
        ActiveFestival? best = null;

        foreach (var festival in All)
        {
            var rule = festival.Rule;

            // 实际节日当天一定落在 [今天 - DaysAfter, 今天 + DaysBefore] 之内
            for (var offset = -rule.DaysAfter; offset <= rule.DaysBefore; offset++)
            {
                var candidate = today.AddDays(offset);
                if (!IsFestivalDay(rule, candidate)) continue;

                // offset 是「实际节日当天相对今天」的偏移：正数表示还没到，负数表示已经过了
                var distance = Math.Abs(offset);

                if (best is null || distance < Math.Abs(best.DayOffset))
                    best = new ActiveFestival(festival, candidate, offset);

                break;
            }
        }

        return best;
    }

    private static FestivalDefinition LunarFestival(string key, string name, FestivalDecoration decoration,
        string[] colors, int month, int day, int before, int after, double density = 1)
        => new(key, name, decoration, colors, new FestivalDateRule(true, month, day, before, after), density);

    private static FestivalDefinition GregorianFestival(string key, string name, FestivalDecoration decoration,
        string[] colors, int month, int day, int before, int after, double density = 1)
        => new(key, name, decoration, colors, new FestivalDateRule(false, month, day, before, after), density);

    /// <summary>指定公历日期是否正好是某个节日的节日当天。</summary>
    private static bool IsFestivalDay(FestivalDateRule rule, DateTime date)
    {
        if (!rule.Lunar)
            return date.Month == rule.Month && date.Day == rule.Day;

        if (date < Lunar.MinSupportedDateTime.Date || date > Lunar.MaxSupportedDateTime.Date) return false;

        lock (Lunar)
        {
            var lunarYear = Lunar.GetYear(date);
            var rawMonth = Lunar.GetMonth(date);
            var leapMonth = Lunar.GetLeapMonth(lunarYear);

            // 闰月也占一个月份编号（GetLeapMonth 返回的就是它占的编号），闰月里的同一天不算节日
            if (leapMonth != 0 && rawMonth == leapMonth) return false;

            // 编号还原成常规农历月：闰月之后的月份编号都往后挪了一位
            var month = leapMonth != 0 && rawMonth > leapMonth ? rawMonth - 1 : rawMonth;

            return month == rule.Month && Lunar.GetDayOfMonth(date) == rule.Day;
        }
    }
}
