using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;

namespace HMOL.Core.Launch;

/// <summary>
/// 启动器侧的反作弊环境扫描（只读，本机完成，不上传）。
/// 只在用户开启「联机反作弊校验」时才会被调用；结果写进签名过的 HMOL 会话文件，
/// 联机补丁同样开启反作弊时会合并这些标志并拦截开局。
/// 标志命名与联机补丁保持一致（file:/proc:/port: 等），方便补丁按同一套严重级别判断。
/// </summary>
public static class AntiCheatEnvironmentService
{
    /// <summary>已知修改器的默认监听端口。</summary>
    private const int TrainerDefaultPort = 35271;

    /// <summary>扫描结果。</summary>
    public sealed class ScanResult
    {
        public List<string> Flags { get; } = [];

        public List<string> Details { get; } = [];

        /// <summary>配置里发现的可疑监听端口（如修改器 toml 里写的 port）。</summary>
        internal List<int> Ports { get; } = [];

        /// <summary>最高严重级别：0 正常 / 1 提示 / 2 拦截 / 3 确认作弊。</summary>
        public int Grade
        {
            get
            {
                var max = 0;
                foreach (var flag in Flags) max = Math.Max(max, SeverityOf(flag));
                return max;
            }
        }

        public string FlagCsv => string.Join(",", Flags);
    }

    /// <summary>与联机补丁一致的严重级别判定。</summary>
    public static int SeverityOf(string? flag)
    {
        var f = (flag ?? string.Empty).Trim().ToLowerInvariant();
        if (f.Length == 0) return 0;
        if (f.StartsWith("module:ra2_trainer", StringComparison.Ordinal) || f.StartsWith("module:cheat", StringComparison.Ordinal)) return 3;
        if (f == "file:ra2_trainer_backend.dll" || f == "file:ra2_trainer.exe") return 2;
        if (f == "proc:ra2_trainer") return 2;
        if (f == "wsock32_with_trainer") return 2;
        if (f.StartsWith("module:outside:", StringComparison.Ordinal)) return 2;
        if (f == "session_invalid_sign") return 2;
        if (f == "memory:code_changed" || f == "memory:new_exec_page" || f == "cheat_combo") return 2;
        if (f.StartsWith("hmol:", StringComparison.Ordinal)) return SeverityOf(f[5..]);
        return 1;
    }

    /// <summary>扫描当前机器的作弊特征。</summary>
    /// <param name="gameDir">本次启动的游戏目录；为空时跳过目录文件检查。</param>
    public static ScanResult Scan(string? gameDir)
    {
        var result = new ScanResult();

        try { ScanGameDirectory(result, gameDir); }
        catch { }

        try { ScanProcesses(result); }
        catch { }

        try { ScanDrivers(result); }
        catch { }

        // 组合信号：可疑文件 + 可疑进程/窗口 → 升级为 2 级
        var fileHit = false;
        var procHit = false;
        foreach (var flag in result.Flags)
        {
            if (flag.StartsWith("file:ra2_trainer", StringComparison.Ordinal) || flag.StartsWith("file:suspicious:", StringComparison.Ordinal))
                fileHit = true;
            if (flag == "proc:ra2_trainer" || flag.StartsWith("proc:suspicious", StringComparison.Ordinal) || flag == "proc:cheat_window")
                procHit = true;
        }
        if (fileHit && procHit) AddFlag(result, "cheat_combo");

        try { ScanPorts(result); }
        catch { }

        return result;
    }

    private static void ScanGameDirectory(ScanResult result, string? gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;

        string[] files;
        try { files = Directory.GetFiles(gameDir); }
        catch { return; }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name.Length > 0) names.Add(name);
        }

        var hasBackendDll = names.Contains("ra2_trainer_backend.dll");
        var hasBackendExe = names.Contains("ra2_trainer.exe");
        var hasBackendToml = names.Contains("ra2_trainer_backend.toml");
        var hasBackendLog = names.Contains("ra2_trainer_backend.log");

        if (hasBackendDll)
        {
            AddFlag(result, "file:ra2_trainer_backend.dll");
            result.Details.Add("file=ra2_trainer_backend.dll");
        }
        if (hasBackendExe)
        {
            AddFlag(result, "file:ra2_trainer.exe");
            result.Details.Add("file=ra2_trainer.exe");
        }
        if (hasBackendToml)
        {
            AddFlag(result, "file:ra2_trainer_backend.toml");
            var port = ReadTomlPort(Path.Combine(gameDir, "ra2_trainer_backend.toml"));
            if (port > 0 && !result.Ports.Contains(port)) result.Ports.Add(port);
            result.Details.Add("file=ra2_trainer_backend.toml port=" + port);
        }
        if (hasBackendLog)
        {
            AddFlag(result, "file:ra2_trainer_backend.log");
            result.Details.Add("file=ra2_trainer_backend.log");
        }
        if (names.Contains("wsock32.dll"))
        {
            AddFlag(result, "wsock32_proxy");
            result.Details.Add("file=wsock32.dll");
            if (hasBackendDll || hasBackendExe || hasBackendToml || hasBackendLog)
                AddFlag(result, "wsock32_with_trainer");
        }

        foreach (var name in names)
        {
            var lower = name.ToLowerInvariant();
            if (!lower.EndsWith(".dll", StringComparison.Ordinal)
                && !lower.EndsWith(".exe", StringComparison.Ordinal)
                && !lower.EndsWith(".toml", StringComparison.Ordinal)
                && !lower.EndsWith(".bat", StringComparison.Ordinal)
                && !lower.EndsWith(".cmd", StringComparison.Ordinal)
                && !lower.EndsWith(".ps1", StringComparison.Ordinal)) continue;

            if (!NameLooksLikeCheat(lower)) continue;
            if (lower is "ra2_trainer_backend.dll" or "ra2_trainer.exe" or "ra2_trainer_backend.toml") continue;

            AddFlag(result, "file:suspicious:" + lower);
            result.Details.Add("file=" + lower);
        }
    }

    private static void ScanProcesses(ScanResult result)
    {
        var processes = Process.GetProcesses();
        foreach (var process in processes)
        {
            try
            {
                var name = (process.ProcessName ?? string.Empty).ToLowerInvariant();
                if (name == "ra2_trainer")
                {
                    AddFlag(result, "proc:ra2_trainer");
                    result.Details.Add("process=ra2_trainer");
                }
                else if (name.StartsWith("cheatengine", StringComparison.Ordinal)
                         || name.Contains("cheat engine", StringComparison.Ordinal)
                         || name.Contains("cheatengine", StringComparison.Ordinal))
                {
                    AddFlag(result, "proc:cheat_engine");
                    result.Details.Add("process=" + name);
                }
                else if (ProcessNameSuspicious(name))
                {
                    AddFlag(result, "proc:suspicious:" + name);
                    result.Details.Add("process=" + name);
                }

                var title = string.Empty;
                try { title = process.MainWindowTitle ?? string.Empty; } catch { }
                if (title.Length > 0 && WindowTitleSuspicious(title, name))
                {
                    AddFlag(result, "proc:cheat_window");
                    result.Details.Add("window=" + name + ":" + title);
                }
            }
            catch { }
            finally { try { process.Dispose(); } catch { } }
        }
    }

    private static void ScanDrivers(ScanResult result)
    {
        var drivers = Path.Combine(Environment.SystemDirectory, "drivers");
        if (File.Exists(Path.Combine(drivers, "dbk64.sys")) || File.Exists(Path.Combine(drivers, "dbk32.sys")))
        {
            AddFlag(result, "ce_driver");
            result.Details.Add("driver=dbk64/dbk32");
        }
    }

    private static void ScanPorts(ScanResult result)
    {
        var watch = new HashSet<int> { TrainerDefaultPort };
        foreach (var port in result.Ports) watch.Add(port);

        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        foreach (var endpoint in listeners)
        {
            if (!watch.Contains(endpoint.Port)) continue;
            AddFlag(result, "port:" + endpoint.Port);
            result.Details.Add("listen=" + endpoint);
        }
    }

    private static bool ProcessNameSuspicious(string name)
    {
        if (name.Length == 0) return false;
        if (name.StartsWith("cheatengine", StringComparison.Ordinal) || name.Contains("cheat engine", StringComparison.Ordinal)) return false;
        return NameLooksLikeCheat(name) || name.Contains("gamemaster", StringComparison.Ordinal);
    }

    /// <summary>文件名 / 进程名里是否带有明显的修改器/作弊工具关键词。</summary>
    private static bool NameLooksLikeCheat(string lower)
    {
        if (lower.Length == 0) return false;
        return lower.Contains("trainer", StringComparison.Ordinal)
               || lower.Contains("cheat", StringComparison.Ordinal)
               || lower.Contains("修改", StringComparison.Ordinal)
               || lower.Contains("辅助", StringComparison.Ordinal)
               || lower.Contains("外挂", StringComparison.Ordinal)
               || lower.Contains("作弊", StringComparison.Ordinal)
               || lower.Contains("wemod", StringComparison.Ordinal);
    }

    private static bool WindowTitleSuspicious(string title, string procName)
    {
        var t = title.ToLowerInvariant();
        if (t.Length == 0) return false;

        // 浏览器标题可能只是网页内容，不据此判修改器
        var skip = new[] { "chrome", "msedge", "firefox", "iexplore", "opera", "brave", "explorer", "360se", "qqbrowser" };
        foreach (var item in skip)
            if (procName.Contains(item, StringComparison.Ordinal)) return false;

        return t.Contains("修改器", StringComparison.Ordinal)
               || t.Contains("修改大师", StringComparison.Ordinal)
               || t.Contains("红警修改", StringComparison.Ordinal)
               || t.Contains("尤里的复仇修改", StringComparison.Ordinal)
               || t.Contains("外挂", StringComparison.Ordinal)
               || t.Contains("作弊", StringComparison.Ordinal)
               || t.Contains("cheat engine", StringComparison.Ordinal)
               || t.Contains("cheatengine", StringComparison.Ordinal)
               || t.Contains("red alert 2 trainer", StringComparison.Ordinal)
               || t.Contains("ra2 trainer", StringComparison.Ordinal)
               || t.Contains("风灵月影", StringComparison.Ordinal)
               || t.Contains("wemod", StringComparison.Ordinal)
               || t.Contains("trainer", StringComparison.Ordinal);
    }

    private static int ReadTomlPort(string path)
    {
        try
        {
            if (!File.Exists(path)) return 0;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.StartsWith('#') || !line.StartsWith("port", StringComparison.OrdinalIgnoreCase)) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (int.TryParse(line[(eq + 1)..].Trim(), out var port) && port is > 0 and <= 65535) return port;
            }
        }
        catch { }
        return 0;
    }

    private static void AddFlag(ScanResult result, string flag)
    {
        if (flag.Length == 0 || result.Flags.Contains(flag)) return;
        result.Flags.Add(flag);
    }
}
