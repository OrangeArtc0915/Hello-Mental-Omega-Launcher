using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using HMOL.Core.Instances;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.Core.Launch;

/// <summary>
/// 反作弊记录：只记「哪个玩家、什么级别、什么特征、何时/如何处理」，本机落地、不上传。
/// 启动器预检和联机补丁都往游戏目录的同一份 JSONL 历史文件里追加。
/// </summary>
public static class AntiCheatHistory
{
    public const string FileName = "HMOL.anticheat.history.jsonl";

    private const int MaxRecords = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public sealed class AntiCheatRecord
    {
        public string Time { get; set; } = string.Empty;

        public string Player { get; set; } = string.Empty;

        public int Grade { get; set; }

        public List<string> Flags { get; set; } = [];

        public string Action { get; set; } = string.Empty;

        public string Stage { get; set; } = string.Empty;

        public string Source { get; set; } = string.Empty;

        public string Host { get; set; } = string.Empty;

        /// <summary>从哪个实例目录读到（不入文件，仅供界面显示）。</summary>
        [JsonIgnore]
        public string InstanceName { get; set; } = string.Empty;
    }

    /// <summary>往指定游戏目录的反作弊历史文件追加一条记录。</summary>
    public static void Append(string? gameDir, AntiCheatRecord record)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;
            if (record.Grade <= 0) return;

            var copy = new AntiCheatRecord
            {
                Time = string.IsNullOrWhiteSpace(record.Time)
                    ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    : record.Time.Trim(),
                Player = Clean(record.Player),
                Grade = Math.Clamp(record.Grade, 1, 3),
                Flags = record.Flags
                    .Select(Clean)
                    .Where(flag => flag.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                Action = Clean(record.Action),
                Stage = Clean(record.Stage),
                Source = Clean(record.Source),
                Host = Clean(record.Host)
            };

            var line = JsonSerializer.Serialize(copy, JsonOptions) + "\n";
            File.AppendAllText(Path.Combine(gameDir, FileName), line, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("写入反作弊记录失败：{0}", ex.Message));
        }
    }

    /// <summary>汇总所有实例游戏目录里的反作弊记录，按时间倒序返回最近 500 条。</summary>
    public static IReadOnlyList<AntiCheatRecord> ReadAll()
    {
        var results = new List<AntiCheatRecord>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var instance in InstanceStore.All)
            {
                var dir = instance.EffectiveGameDir;
                if (string.IsNullOrWhiteSpace(dir)) continue;

                var full = Path.GetFullPath(dir);
                if (!directories.ContainsKey(full)) directories[full] = instance.Name;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("枚举实例目录失败：{0}", ex.Message));
        }

        foreach (var pair in directories)
        {
            var path = Path.Combine(pair.Key, FileName);
            if (!File.Exists(path)) continue;

            try
            {
                foreach (var raw in File.ReadLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0) continue;

                    AntiCheatRecord? record;
                    try
                    {
                        record = JsonSerializer.Deserialize<AntiCheatRecord>(line, JsonOptions);
                    }
                    catch
                    {
                        continue;
                    }

                    if (record is null || record.Grade <= 0) continue;

                    record.Player = Clean(record.Player);
                    record.Action = Clean(record.Action);
                    record.Stage = Clean(record.Stage);
                    record.Source = Clean(record.Source);
                    record.Host = Clean(record.Host);
                    record.Flags = (record.Flags ?? [])
                        .Select(Clean)
                        .Where(flag => flag.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    record.InstanceName = pair.Value;

                    var key = string.Join("|",
                        record.Time, record.Player, record.Grade, record.Action, record.Stage,
                        string.Join(",", record.Flags));
                    if (!seen.Add(key)) continue;

                    results.Add(record);
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("读取反作弊记录失败：{0}", ex.Message));
            }
        }

        return results
            .OrderByDescending(record => record.Time, StringComparer.Ordinal)
            .Take(MaxRecords)
            .ToList();
    }

    public static string DescribeFlag(string? flag)
    {
        var raw = (flag ?? string.Empty).Trim();
        if (raw.Length == 0) return string.Empty;

        var lower = raw.ToLowerInvariant();
        if (lower.StartsWith("hmol:", StringComparison.Ordinal))
            return Loc.F("启动器预检：{0}", DescribeFlag(raw[5..]));

        if (lower == "proc:cheat_window") return Loc.T("检测到修改器/作弊工具窗口");
        if (lower == "proc:ra2_trainer") return Loc.T("检测到 ra2_trainer");
        if (lower == "proc:cheat_engine") return Loc.T("检测到 Cheat Engine");
        if (lower == "wsock32_proxy") return Loc.T("游戏目录存在 wsock32.dll 代理");
        if (lower == "wsock32_with_trainer") return Loc.T("同时存在 wsock32.dll 与修改器文件");
        if (lower == "cheat_combo") return Loc.T("同时检测到修改器文件与进程/窗口");
        if (lower == "ce_driver") return Loc.T("检测到 Cheat Engine 驱动");
        if (lower == "memory:code_changed") return Loc.T("游戏代码段在运行中被修改");
        if (lower == "memory:new_exec_page") return Loc.T("游戏进程出现新的可执行内存页");
        if (lower == "session_invalid_sign") return Loc.T("HMOL 会话签名无效");
        if (lower == "ac_disabled") return Loc.T("未开启反作弊校验");
        if (lower == "spawn_mismatch") return Loc.T("spawn 配置摘要不一致");
        if (lower == "manifest_mismatch") return Loc.T("游戏文件清单不一致");
        if (lower == "map_mismatch") return Loc.T("地图哈希不一致");
        if (lower == "nonce_mismatch") return Loc.T("应答 nonce 不匹配");
        if (lower == "no_response") return Loc.T("未响应反作弊校验");
        if (lower == "unknown") return Loc.T("未知风险");

        if (lower.StartsWith("file:", StringComparison.Ordinal))
            return Loc.F("可疑文件 {0}", raw[5..]);
        if (lower.StartsWith("proc:suspicious", StringComparison.Ordinal))
            return Loc.F("可疑修改/辅助工具进程 {0}", raw[5..]);
        if (lower.StartsWith("proc:", StringComparison.Ordinal))
            return Loc.F("可疑进程 {0}", raw[5..]);
        if (lower.StartsWith("port:", StringComparison.Ordinal))
            return Loc.F("可疑监听端口 {0}", raw[5..]);
        if (lower.StartsWith("module:", StringComparison.Ordinal))
            return Loc.F("可疑模块 {0}", raw[7..]);

        return raw;
    }

    public static string DescribeAction(string? action)
    {
        var value = (action ?? string.Empty).Trim();
        return value.ToLowerInvariant() switch
        {
            "warn" => Loc.T("提示"),
            "blocked" => Loc.T("已拦截"),
            "kicked" => Loc.T("已移出"),
            "aborted" => Loc.T("已中止对局"),
            "host_blocked" => Loc.T("房主校验未通过"),
            "host_warn" => Loc.T("房主环境提示"),
            _ => value
        };
    }

    public static string DescribeStage(string? stage)
    {
        var value = (stage ?? string.Empty).Trim();
        return value.ToLowerInvariant() switch
        {
            "precheck" => Loc.T("启动前预检"),
            "preflight" => Loc.T("开局校验"),
            "ingame" => Loc.T("局中检测"),
            "verdict" => Loc.T("房主裁定"),
            "heartbeat" => Loc.T("局中心跳"),
            _ => value
        };
    }

    private static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\u0001' or '\u0002') continue;
            builder.Append(ch);
        }

        return builder.ToString().Trim();
    }
}
