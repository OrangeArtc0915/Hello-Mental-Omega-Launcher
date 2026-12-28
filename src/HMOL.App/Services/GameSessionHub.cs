using System.Diagnostics;
using System.IO;
using System.Windows;
using HMOL.App.Controls;
using HMOL.App.Windows;
using HMOL.Core.Instances;
using HMOL.Core.Launch;
using HMOL.Core.Logging;
using HMOL.Core.Localization;
using HMOL.Core.Multiplayer;

namespace HMOL.App.Services;

/// <summary>
/// 游戏进程会话的共享入口。主页与实例页都能发起启动，若各自持有会话就会出现两个「运行中」状态，
/// 因此统一放在这里：同一时刻只允许一个会话，日志转投运行日志页的游戏日志，退出后释放句柄。
/// </summary>
internal static class GameSessionHub
{
    private static GameProcessSession? _session;

    /// <summary>游戏是否正在运行。</summary>
    public static bool IsRunning => _session is { IsRunning: true };

    /// <summary>会话状态变化（启动成功 / 已退出）。可能在后台线程触发，订阅方自行切回 UI 线程。</summary>
    public static event Action? StateChanged;

    /// <summary>游戏正常退出或结束后的通知（实例、退出码、本次游玩时长）。可能在后台线程触发。</summary>
    public static event Action<GameInstance, int?, TimeSpan>? GameExited;

    /// <summary>启动失败的通知（实例、可读原因）。可能在后台线程触发，界面层据此弹出「启动失败自动诊断」。</summary>
    public static event Action<GameInstance, string>? LaunchFailed;

    private static void RaiseLaunchFailed(GameInstance? instance, string? error)
    {
        if (instance is null || string.IsNullOrWhiteSpace(error)) return;

        try { LaunchFailed?.Invoke(instance, error); }
        catch (Exception ex) { Log.Warn(Loc.F("处理启动失败通知失败：{0}", ex.Message)); }
    }

    /// <summary>
    /// 启动指定实例的游戏。失败时通过 error 给出可读原因。
    /// 启动成功会把「上次启动时间」写进实例配置并落盘（<see cref="InstanceStore.Save"/>），重启程序后仍保留。
    /// </summary>
    public static bool TryLaunch(GameInstance instance, out string? error)
    {
        error = null;

        if (!CheckBeforeLaunch(GetOwnerWindow(), instance, instance.Executable, out var blockedByUser))
        {
            if (blockedByUser) error = null;
            return false;
        }

        var started = TryLaunchExecutable(instance, instance.Executable, null, out error);
        if (!started) RaiseLaunchFailed(instance, error);
        return started;
    }

    /// <summary>
    /// 启动游戏。给实例配了 2 个以上版本时，先让用户选这次启动哪个版本；
    /// 只有一个版本（或没配版本）时与 <see cref="TryLaunch"/> 完全等价。
    /// 返回 false 表示这次没启动（用户取消了选择，或启动失败），失败原因在 <paramref name="error"/>。
    /// </summary>
    public static bool TryLaunchPicked(Window? owner, GameInstance instance, out string? error)
    {
        error = null;

        if (!instance.HasMultipleVersions)
        {
            if (!CheckBeforeLaunch(owner, instance, instance.Executable, out _)) return false;
            var started = TryLaunchExecutable(instance, instance.Executable, null, out error);
            if (!started) RaiseLaunchFailed(instance, error);
            return started;
        }

        var version = PickVersion(owner, instance);
        if (version is null) return false;

        if (!CheckBeforeLaunch(owner, instance, version.Executable, out _)) return false;

        var startedVersion = TryLaunchVersion(instance, version, out error);
        if (!startedVersion) RaiseLaunchFailed(instance, error);
        return startedVersion;
    }

    /// <summary>
    /// 异步启动入口：版本选择、启动前检查仍在界面线程完成，写盘与拉起进程放到后台线程，
    /// 点击后界面能立刻刷新出「正在启动…」而不被卡住。
    /// 返回 <c>(false, null)</c> 表示用户取消了版本选择或启动前检查。
    /// </summary>
    public static async Task<(bool Started, string? Error)> TryLaunchPickedAsync(Window? owner, GameInstance instance)
    {
        if (IsRunning)
        {
            var runningError = Loc.T("游戏已经在运行中。");
            RaiseLaunchFailed(instance, runningError);
            return (false, runningError);
        }

        string? executable = instance.Executable;
        string? versionName = null;

        if (instance.HasMultipleVersions)
        {
            var version = PickVersion(owner, instance);
            if (version is null) return (false, null);

            executable = version.Executable;
            versionName = version.DisplayName;
        }

        var check = await Task.Run(() => LaunchPreCheckService.Check(instance, executable));

        if (!ConfirmLaunchOnUi(owner, instance, check)) return (false, null);

        var result = await Task.Run(() => LaunchOnWorker(instance, executable, versionName));

        if (!result.Started) RaiseLaunchFailed(instance, result.Error);
        return result;
    }

    private static Window? GetOwnerWindow()
        => Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
           ?? Application.Current?.MainWindow;

    /// <summary>
    /// 启动前检查：有硬错误时直接提示并阻止启动；只有非阻塞警告时让用户选择「仍然启动 / 取消」。
    /// 检查全部通过时不弹任何窗口。
    /// </summary>
    private static bool CheckBeforeLaunch(Window? owner, GameInstance instance, string? executable, out bool blockedByUser)
    {
        blockedByUser = false;
        var check = LaunchPreCheckService.Check(instance, executable);
        if (!ConfirmLaunchOnUi(owner, instance, check))
        {
            blockedByUser = true;
            return false;
        }

        return true;
    }

    private static bool ConfirmLaunchOnUi(Window? owner, GameInstance instance, LaunchCheckResult check)
    {
        var target = owner ?? GetOwnerWindow();
        var dispatcher = target?.Dispatcher ?? Application.Current?.Dispatcher;

        if (dispatcher is null || dispatcher.CheckAccess())
            return ConfirmLaunch(target, instance, check);

        return dispatcher.Invoke(() => ConfirmLaunch(target, instance, check));
    }

    private static bool ConfirmLaunch(Window? owner, GameInstance instance, LaunchCheckResult check)
    {
        if (!check.HasIssues) return true;

        var blocking = check.Items.Where(item => item.Blocking).ToList();

        if (blocking.Count > 0)
        {
            var text = string.Join("\n\n", blocking.Select(item => item.Title + "\n" + item.Detail));
            var title = Loc.T("无法启动游戏");

            if (owner is null) MessageBox.Show(text, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            else MessageBox.Show(owner, text, title, MessageBoxButton.OK, MessageBoxImage.Warning);

            return false;
        }

        var detail = string.Join("\n\n", check.Items.Select(item => "• " + item.Title + "\n" + item.Detail));

        var options = new[]
        {
            new ChoiceOption(Loc.T("仍然启动"), "continue"),
            new ChoiceOption(Loc.T("取消"), "cancel")
        };

        var picked = ChoiceWindow.Ask(owner, Loc.T("启动前检查"),
            Loc.F("启动「{0}」之前检查到一些情况：", instance.Name), detail, options);

        return picked == "continue";
    }

    /// <summary>弹出多版本选择框；取消（或找不到对应版本）返回 null。</summary>
    private static InstanceVersion? PickVersion(Window? owner, GameInstance instance)
    {
        // 按钮文字用版本名（用户起的名字），细节里补上各自的可执行文件名
        var options = instance.Versions
            .Select(item => new ChoiceOption(item.DisplayName, item.Executable))
            .Append(new ChoiceOption(Loc.T("取消"), Cancel))
            .ToArray();

        var detail = Loc.F("这个实例配了 {0} 个版本，请选择这次启动哪个：\n{1}",
            instance.Versions.Count,
            string.Join("\n", instance.Versions.Select(item =>
                Loc.F("  · {0} → {1}", item.DisplayName, Path.GetFileName(item.Executable)))));

        var picked = ChoiceWindow.Ask(owner, Loc.T("选择要启动的版本"),
            Loc.F("「{0}」配了多个版本，启动前先选一个。", instance.Name),
            detail, options);

        if (picked is null || picked == Cancel) return null;

        return instance.Versions.FirstOrDefault(item =>
            string.Equals(item.Executable, picked, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>后台线程上的实际启动；失败原因照常交给调用方弹窗。</summary>
    private static (bool Started, string? Error) LaunchOnWorker(GameInstance instance, string? executable, string? versionName)
        => TryLaunchExecutable(instance, executable, versionName, out var error) ? (true, null) : (false, error);

    /// <summary>取消按钮的标识值。</summary>
    private const string Cancel = "cancel";

    /// <summary>用指定版本启动（日志里会带上版本名，便于回看启动的是哪个版本）。</summary>
    private static bool TryLaunchVersion(GameInstance instance, InstanceVersion version, out string? error)
        => TryLaunchExecutable(instance, version.Executable, version.DisplayName, out error);

    /// <summary>真正的启动：<paramref name="executable"/> 是要跑的主程序（空表示按类型自动探测）。</summary>
    private static bool TryLaunchExecutable(GameInstance instance, string? executable, string? versionName, out string? error)
    {
        error = null;

        if (IsRunning)
        {
            error = Loc.T("游戏已经在运行中。");
            return false;
        }

        var watch = Stopwatch.StartNew();
        var profileMs = 0L;
        var stampMs = 0L;
        var registryMs = 0L;

        if (instance.IsolationEnabled)
        {
            if (!IsolationService.EnsureProfile(instance, out var isolationError))
            {
                error = Loc.F("隔离目录不可用：{0}", isolationError);
                return false;
            }

            profileMs = watch.ElapsedMilliseconds;
            watch.Restart();
        }

        var gameDir = instance.EffectiveGameDir;

        // 启动前自动备份存档（默认开启，没有存档时自动跳过）
        SaveGameService.AutoBackupBeforeLaunch(instance);

        HmolSessionStamp.Write(instance, executable, MultiplayerSettingsStore.Current.LanPort);
        stampMs = watch.ElapsedMilliseconds;
        watch.Restart();

        var registrySnapshot = IsolationService.ApplyLaunchRegistry(gameDir);
        registryMs = watch.ElapsedMilliseconds;
        watch.Restart();

        if (!GameLauncher.TryLaunch(gameDir, instance.Kind, executable, out var session, out error,
                instance.RunAsAdmin, instance.ProcessPriority, instance.PreferHighPerformanceGpu)
            || session is null)
        {
            IsolationService.RestoreLaunchRegistry(registrySnapshot);
            return false;
        }

        var launchMs = watch.ElapsedMilliseconds;

        Attach(session, registrySnapshot, instance);
        RecordLaunch(instance, versionName);
        StateChanged?.Invoke();

        Log.Info(Loc.F("启动准备耗时：隔离目录 {0} ms，会话文件 {1} ms，注册表 {2} ms，拉起进程 {3} ms",
            profileMs, stampMs, registryMs, launchMs));
        return true;
    }

    /// <summary>把启动时间 / 启动次数写进实例并落盘。只写文件、不动内存列表、不触发 Changed，界面由调用方自行刷新。</summary>
    private static void RecordLaunch(GameInstance instance, string? versionName)
    {
        instance.LastLaunchedAt = DateTime.Now;
        instance.PlayCount++;

        if (!InstanceStore.Save(instance)) return;

        Log.Info(versionName is null
            ? Loc.F("已记录实例「{0}」的启动时间：{1:yyyy-MM-dd HH:mm:ss}（第 {2} 次启动）",
                instance.Name, instance.LastLaunchedAt, instance.PlayCount)
            : Loc.F("已记录实例「{0}」版本「{1}」的启动时间：{2:yyyy-MM-dd HH:mm:ss}（第 {3} 次启动）",
                instance.Name, versionName, instance.LastLaunchedAt, instance.PlayCount));
    }

    /// <summary>结束当前游戏进程（含子进程树）。进程退出后由会话自身收尾。</summary>
    public static void Kill() => _session?.Kill();

    private static void Attach(GameProcessSession session, IsolationService.LaunchRegistrySnapshot? registrySnapshot,
        GameInstance instance)
    {
        _session = session;
        var startedAt = DateTime.Now;

        session.LineReceived += line => ActivityLog.Write(LogSource.Game, line.Text, line.Level);

        session.Exited += code =>
        {
            // 先摘掉会话再通知界面，避免界面在退出事件里又读到旧会话
            if (ReferenceEquals(_session, session)) _session = null;

            IsolationService.RestoreLaunchRegistry(registrySnapshot);

            var duration = DateTime.Now - startedAt;
            if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;

            instance.PlaySeconds += (long)duration.TotalSeconds;

            try { InstanceStore.Upsert(instance); }
            catch (Exception ex) { Log.Warn(Loc.F("保存游玩时长失败：{0}", ex.Message)); }

            ActivityLog.Write(LogSource.Game,
                code is null ? Loc.T("游戏进程已结束") : Loc.F("游戏进程已结束（退出码 {0}）", code));

            session.Dispose();

            try { GameExited?.Invoke(instance, code, duration); }
            catch (Exception ex) { Log.Warn(Loc.F("处理游戏退出通知失败：{0}", ex.Message)); }

            StateChanged?.Invoke();
        };
    }
}
