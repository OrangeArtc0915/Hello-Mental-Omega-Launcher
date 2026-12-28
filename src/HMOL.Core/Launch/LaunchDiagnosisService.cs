using System.IO;
using System.Text;
using HMOL.Core.Diagnostics;
using HMOL.Core.Instances;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.Core.Launch;

/// <summary>
/// 启动失败自动诊断：汇总错误信息、启动前检查、游戏体检提醒、最近调试日志与启动器日志尾行，
/// 生成一份可直接复制给他人排查的文本。
/// </summary>
public static class LaunchDiagnosisService
{
    public static string Build(GameInstance? instance, string? error)
    {
        var builder = new StringBuilder();

        builder.AppendLine(Loc.T("启动失败自动诊断"));
        builder.AppendLine(Loc.F("实例：{0}", instance?.Name ?? Loc.T("未知")));
        builder.AppendLine(Loc.F("错误信息：{0}", string.IsNullOrWhiteSpace(error) ? Loc.T("未知错误") : error.Trim()));
        builder.AppendLine();

        if (instance is not null)
        {
            try
            {
                var precheck = LaunchPreCheckService.Check(instance, instance.Executable);

                if (precheck.HasIssues)
                {
                    builder.AppendLine(Loc.T("启动前检查："));
                    foreach (var item in precheck.Items.Take(8))
                        builder.AppendLine(Loc.F("  · {0}：{1}", item.Title, item.Detail.Replace("\n", " ")));
                    builder.AppendLine();
                }

                var health = GameHealthService.Check(instance);
                var issues = health.Items
                    .Where(item => item.Level is HealthLevel.Warn or HealthLevel.Fail)
                    .Take(8)
                    .ToList();

                if (issues.Count > 0)
                {
                    builder.AppendLine(Loc.T("游戏体检提醒："));
                    foreach (var item in issues)
                        builder.AppendLine(Loc.F("  · {0}：{1}", item.Title, item.Detail.Replace("\n", " ")));
                    builder.AppendLine();
                }

                var debugDir = Path.Combine(instance.GameDir, "debug");
                if (Directory.Exists(debugDir))
                {
                    var newest = new DirectoryInfo(debugDir).GetFiles("*.log")
                        .OrderByDescending(file => file.LastWriteTime)
                        .FirstOrDefault();

                    if (newest is not null)
                    {
                        builder.AppendLine(Loc.F("最近游戏调试日志：{0}（{1:yyyy-MM-dd HH:mm}）", newest.Name, newest.LastWriteTime));
                        builder.AppendLine();
                    }
                }
            }
            catch (Exception ex)
            {
                builder.AppendLine(Loc.F("诊断检查时出错：{0}", ex.Message));
                builder.AppendLine();
            }
        }

        try
        {
            var logFile = Log.Current?.CurrentFile;
            if (!string.IsNullOrWhiteSpace(logFile) && File.Exists(logFile))
            {
                string text;

                using (var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    text = reader.ReadToEnd();
                }

                var tail = text.Split('\n')
                    .Select(line => line.Trim())
                    .Where(line => line.Length > 0)
                    .TakeLast(8)
                    .ToList();

                if (tail.Count > 0)
                {
                    builder.AppendLine(Loc.T("最近启动器日志："));
                    foreach (var line in tail) builder.AppendLine("  " + line);
                    builder.AppendLine();
                }
            }
        }
        catch
        {
            // 读日志尾行失败不影响诊断主体
        }

        builder.Append(Loc.T("建议：前往「实例管理 → 工具与清理」运行完整体检，或到「运行日志」页导出诊断包。"));
        return builder.ToString();
    }
}
