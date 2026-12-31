using System.Security.Cryptography;
using System.Text;
using HMOL.Core.App;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using HMOL.Core.Packages;

namespace HMOL.Core.Launch;

/// <summary>
/// 启动游戏前，把「本次启动是谁、装了哪些包」写到游戏目录里的
/// <c>HMOL.session.txt</c>。
///
/// <para>
/// 联机扩展组件在局域网大厅点「开始游戏」时会读这个文件，
/// 把 HMOL 版本与实例已装包清单通过大厅消息发给对端，双方核对后再开局。
/// 文件放在客户端主程序旁边，组件用 <c>AppDomain.BaseDirectory</c> 就能找到；
/// 不通过 HMOL 启动时没有这个文件，组件会提示「未检测到 HMOL 会话信息」并跳过核对。
/// </para>
/// </summary>
public static class HmolSessionStamp
{
    /// <summary>联机组件读取的固定文件名。</summary>
    public const string FileName = "HMOL.session.txt";

    /// <summary>联机补丁侧反作弊校验读取的会话协议版本。</summary>
    private const string AntiCheatVersion = "1";

    /// <summary>与联机补丁共用的会话 HMAC 密钥（只能防普通手改/旧文件复用，不是密码学级不可伪造）。</summary>
    private const string AntiCheatSecret = "HMOL-AC-SESSION-V1";

    private const long MaxManifestFileBytes = 32L * 1024 * 1024;

    /// <summary>
    /// 写入会话信息。失败只记日志，不影响启动本身。
    /// </summary>
    /// <param name="instance">本次启动的实例。</param>
    /// <param name="executable">本次选中的主程序（可能为空，表示按类型自动探测）。</param>
    /// <param name="lanPort">MO 局域网大厅的 TCP 端口（0 表示不写，客户端回退 1233）。</param>
    public static void Write(GameInstance instance, string? executable, int lanPort = 0)
    {
        try
        {
            var directories = ResolveDirectories(instance, executable);
            if (directories.Count == 0)
            {
                Log.Warn(Loc.T("找不到游戏目录，联机前检查会提示未检测到 HMOL"));
                return;
            }

            var packages = instance.InstalledPackages.Values
                .SelectMany(list => list)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(Sanitize)
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var resolvedExe = GameLocator.ResolveExecutable(instance.EffectiveGameDir, executable)
                              ?? (string.IsNullOrWhiteSpace(executable) ? null : executable);
            var exeRel = RelativePath(instance.EffectiveGameDir, resolvedExe);
            var manifest = BuildManifest(instance, resolvedExe);
            var nonce = NewNonceHex();
            var unixTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

            // 启动器侧反作弊（默认关闭）：开启后做一次只读环境扫描，结果要参与会话签名。
            // 补丁侧同样开启反作弊时会合并这里的标志，检测到外挂（2 级及以上）就拦截开局。
            // 实例被导出者锁定为强制反作弊时，无论全局开关如何都按开启处理，并写入 AC-LOCK=1，
            // 联机补丁看到后会在本次会话强制启用校验（即使补丁自身开关是关闭的）。
            var acLocked = instance.IsAntiCheatLocked;
            var acEnabled = acLocked || SettingsStore.Current.MultiplayerAntiCheat;
            var playerName = ResolvePlayerName();
            var acGrade = 0;
            var acFlags = string.Empty;
            if (acEnabled)
            {
                var scan = AntiCheatEnvironmentService.Scan(instance.EffectiveGameDir);
                acGrade = scan.Grade;
                acFlags = string.Join(",", scan.Flags.Select(Sanitize).Where(flag => flag.Length > 0));
                if (acGrade >= 1)
                {
                    Log.Warn(Loc.F("联机反作弊预检：级别 {0}，标志 {1}（详情：{2}）",
                        acGrade, acFlags.Length == 0 ? "无" : acFlags,
                        scan.Details.Count == 0 ? "无" : string.Join("；", scan.Details)));
                    AntiCheatHistory.Append(instance.EffectiveGameDir, new AntiCheatHistory.AntiCheatRecord
                    {
                        Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        Player = playerName,
                        Grade = acGrade,
                        Flags = scan.Flags.ToList(),
                        Action = acGrade >= 2 ? "blocked" : "warn",
                        Stage = "precheck",
                        Source = "launcher",
                        Host = playerName
                    });
                }
                else
                {
                    Log.Info(Loc.T("联机反作弊预检通过：未发现修改器特征"));
                }
            }

            var lines = new List<string>
            {
                "HMOL=" + Sanitize(AppInfo.Version)
            };

            // 客户端补丁用它替代写死的 1233（房主监听、房主自连、客机双击加入三处）。
            if (lanPort is >= 1 and <= 65535)
                lines.Add("LANPORT=" + lanPort);
            foreach (var package in packages)
                lines.Add("PACKAGE=" + package);

            lines.Add("AC-VERSION=" + AntiCheatVersion);
            lines.Add("INSTANCE-ID=" + Sanitize(instance.Id));
            lines.Add("GAME-KIND=" + instance.Kind);
            lines.Add("AC-PLAYER=" + playerName);
            lines.Add("EXE-REL=" + exeRel);
            lines.Add("MANIFEST=" + manifest);
            lines.Add("AC-NONCE=" + nonce);
            lines.Add("AC-TIME=" + unixTime);
            lines.Add("AC-ENABLED=" + (acEnabled ? "1" : "0"));
            lines.Add("AC-GRADE=" + acGrade);
            lines.Add("AC-FLAGS=" + acFlags);
            lines.Add("AC-LOCK=" + (acLocked ? "1" : "0"));

            var canonical = string.Join("\n", lines);
            lines.Add("AC-SIGN=" + SignCanonical(canonical));

            var content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var fileText = string.Join("\r\n", lines) + "\r\n";
            foreach (var directory in directories)
                File.WriteAllText(Path.Combine(directory, FileName), fileText, content);

            Log.Info(Loc.F("已写入联机会话信息：{0}（HMOL {1}，局域网端口 {2}，已装包 {3} 个，清单 {4}）",
                string.Join("、", directories.Select(item => Path.Combine(item, FileName))),
                AppInfo.Version, lanPort, packages.Count,
                manifest.Length == 0 ? "无" : manifest[..12]));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("写入联机会话信息失败（联机前检查会提示未检测到 HMOL）：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 要写会话标记的目录。至少要覆盖「实际运行客户端的那一层」：
    /// MO 启动器 <c>MentalOmegaClient.exe</c> 在游戏根目录，而真正的 CnCNet 客户端是
    /// <c>Resources\clientdx.exe</c>，中继 DLL 也在 <c>Resources\</c> 里，
    /// 它读文件用的是 <c>AppDomain.BaseDirectory</c>（= Resources）。所以两处都要写。
    /// </summary>
    private static List<string> ResolveDirectories(GameInstance instance, string? executable)
    {
        var directories = new List<string>();
        var gameDir = instance.EffectiveGameDir;

        // 主程序解析失败（如未指定可执行文件）时不能对目录路径再取一次 GetDirectoryName，
        // 否则会把上层目录（游戏目录的父目录）也当成写入目标。
        var resolved = GameLocator.ResolveExecutable(gameDir, executable);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            var exeDirectory = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrWhiteSpace(exeDirectory) && Directory.Exists(exeDirectory)) directories.Add(exeDirectory);
        }

        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir)) directories.Add(gameDir);

        var clientDirectory = Path.Combine(gameDir ?? string.Empty, "Resources");
        if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(clientDirectory)) directories.Add(clientDirectory);

        return directories
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>主程序相对游戏目录的路径；不在目录内时退回文件名。</summary>
    private static string RelativePath(string gameDir, string? executablePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(executablePath)) return string.Empty;
            if (string.IsNullOrWhiteSpace(gameDir)) return Sanitize(Path.GetFileName(executablePath));

            var relative = Path.GetRelativePath(gameDir, executablePath);
            if (relative.StartsWith("..", StringComparison.Ordinal)) return Sanitize(Path.GetFileName(executablePath));
            return Sanitize(relative.Replace('\\', '/'));
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 有效文件清单摘要：核心 exe / 规则 INI / 关键 DLL + 已启用包层的文件指纹。
    /// 单文件超过 32MB 时只把大小计入，避免启动前卡住；清单只用于会话签名与双方比对。
    /// </summary>
    private static string BuildManifest(GameInstance instance, string? resolvedExe)
    {
        try
        {
            var gameDir = instance.EffectiveGameDir;
            if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return string.Empty;

            var builder = new StringBuilder();

            var names = new List<string>
            {
                "gamemd.exe", "rulesmo.ini", "artmo.ini", "aimo.ini", "soundmo.ini",
                "ra2md.csf", "Ares.dll", "Phobos.dll", "Syringe.exe",
                "spawner.xdp", "spawner2.xdp", "Ares.mix"
            };

            var exeRel = RelativePath(gameDir, resolvedExe);
            if (exeRel.Length > 0 && !names.Contains(exeRel, StringComparer.OrdinalIgnoreCase)) names.Add(exeRel);

            names.Sort(StringComparer.OrdinalIgnoreCase);

            foreach (var name in names)
            {
                var full = Path.Combine(gameDir, name.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) continue;

                var info = new FileInfo(full);
                var lower = name.ToLowerInvariant();

                if (info.Length > MaxManifestFileBytes)
                {
                    builder.Append(lower).Append('|').Append(info.Length).Append("|big\n");
                    continue;
                }

                builder.Append(lower).Append('|').Append(info.Length).Append('|').Append(Sha256File(full)).Append('\n');
            }

            try
            {
                var layers = PackageLayerService.List(instance)
                    .Where(layer => layer.Enabled)
                    .OrderBy(layer => layer.PackageType, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(layer => layer.PackageName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(layer => layer.Sequence);

                foreach (var layer in layers)
                {
                    builder.Append("layer|").Append(Sanitize(layer.PackageType).ToLowerInvariant())
                        .Append('|').Append(Sanitize(layer.PackageName).ToLowerInvariant())
                        .Append('|').Append(Sanitize(layer.SourceName).ToLowerInvariant()).Append('\n');

                    foreach (var file in layer.Files.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
                    {
                        var rel = PathGuard.NormalizeRelative(file.Path);
                        if (rel.Length == 0) continue;

                        var hash = (file.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
                        var size = file.Size;

                        if (hash.Length == 0)
                        {
                            var full = Path.Combine(gameDir, rel.Replace('/', Path.DirectorySeparatorChar));
                            if (File.Exists(full))
                            {
                                var info = new FileInfo(full);
                                size = info.Length;
                                if (info.Length <= MaxManifestFileBytes) hash = Sha256File(full);
                            }
                        }

                        builder.Append("file|").Append(rel.ToLowerInvariant()).Append('|')
                            .Append(size).Append('|').Append(hash).Append('\n');
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("计算包层清单摘要失败：{0}", ex.Message));
            }

            if (builder.Length == 0) return string.Empty;
            return Sha256Bytes(Encoding.UTF8.GetBytes(builder.ToString()));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("计算会话文件清单摘要失败：{0}", ex.Message));
            return string.Empty;
        }
    }

    /// <summary>本机玩家名：优先用联机昵称，没填时退回系统用户名；用于反作弊记录与补丁归属。</summary>
    private static string ResolvePlayerName()
    {
        var nickname = Sanitize(SettingsStore.Current.Nickname);
        if (nickname.Length > 0) return nickname;

        try
        {
            var user = Sanitize(Environment.UserName);
            if (user.Length > 0) return user;
        }
        catch
        {
            // 取不到用户名时继续用兜底文案
        }

        return Sanitize(Loc.T("本机玩家"));
    }

    private static string NewNonceHex()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string SignCanonical(string canonical)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(AntiCheatSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Sha256File(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Sha256Bytes(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>包名要能原样放进一行文本：去掉换行与补丁消息用的分隔符。</summary>
    private static string Sanitize(string? value)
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
