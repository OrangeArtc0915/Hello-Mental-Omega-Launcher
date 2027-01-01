using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HMOL.App.Controls;
using HMOL.App.Controls.Svg;
using HMOL.App.Interop;
using HMOL.App.Pages;
using HMOL.App.Services;
using HMOL.App.Theme;
using HMOL.App.Windows;
using HMOL.Core.App;
using HMOL.Core.Extensions;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using HMOL.Core.Multiplayer;
using HMOL.Core.Packages;
using HMOL.Core.Security;
using HMOL.Core.Updater;

namespace HMOL.App;

public partial class App : Application
{
    /// <summary>单实例互斥量名。进程存活期间一直持有，退出时由系统回收。</summary>
    private const string MutexName = "HMOL.SingleInstance";

    /// <summary>日志文件的大小上限与保留份数。</summary>
    private const long MaxLogFileSize = 8 * 1024 * 1024;
    private const int MaxLogFileCount = 16;

    private Mutex? _singleInstanceMutex;
    private TrayIcon? _tray;
    private ContextMenu? _trayMenu;

    /// <summary>正在走「重置配置后重启」流程：退出时不要再把内存里的配置写回，否则刚清掉的坏配置又回来了。</summary>
    private bool _repairing;

    public static Logger? Logger { get; private set; }

    /// <summary>系统托盘是否可用。不可用时主窗口关闭就直接退出（退化为「最小化到任务栏」）。</summary>
    internal static bool TrayAvailable { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 所有对话框窗口统一套上启动器外壳：无系统标题栏、自绘关闭按钮、顶部可拖动。
        // 之所以不用隐式样式：WPF 的隐式样式只认精确类型，放在 Application.Resources 里的
        // 无 key「Style TargetType="Window"」不会作用到 Window 的派生类，而对话框全是派生类。
        // 类处理器注册在 Window 上，派生类实例同样会触发。
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnWindowLoaded));

        // 窗口外壳模板（Controls.xaml）里的自绘关闭按钮要绑命令，因为样式表里挂不了事件处理器。
        // 按 Window 类型注册，所有窗口一次生效——CanExecute 必须同时放行，否则按钮呈灰色不可点。
        CommandManager.RegisterClassCommandBinding(typeof(Window), new CommandBinding(
            AppCommands.CloseWindow,
            (sender, _) => ((Window)sender).Close(),
            (sender, args) => args.CanExecute = true));

        // 提权实例（--elevated <任务名> --result <结果文件>）必须最先分流：
        // 它要和主实例并存，不能占单实例互斥量，也不能建窗口与托盘。
        if (ElevatedTasks.TryParse(e.Args, out var elevated))
        {
            InitializeLogging();
            Log.Info(Loc.F("以管理员身份执行提权任务：{0}", elevated.Task));

            var code = 1;

            try { code = ElevatedTasks.RunAsync(elevated).GetAwaiter().GetResult(); }
            catch (Exception ex) { Log.Error(Loc.T("提权任务执行失败"), ex); }

            Shutdown(code);
            return;
        }

        // 开机自启拉起：注册表里的命令行带 --autostart，启动后只驻留托盘、不显示主窗口
        var autoStart = AutoStartManager.IsAutoStartLaunch(e.Args);

        // 单实例判定必须最先做：重复双击时第二个进程只提示一下然后退出，不显示窗口。
        // Debug 构建允许用环境变量加后缀，这样截图进程可以和用户正在用的正式实例并存。
#if DEBUG
        var mutexName = Environment.GetEnvironmentVariable("HMOL_MUTEX_SUFFIX") is { Length: > 0 } suffix
            ? MutexName + "." + suffix
            : MutexName;
#else
        const string mutexName = MutexName;
#endif
        _singleInstanceMutex = new Mutex(true, mutexName, out var createdNew);
        if (!createdNew)
        {
            InitializeLogging();
            Log.Info(Loc.T("检测到已有实例在运行，本次启动已退出"));

            // 自启拉起时已经有实例了，安静退出即可，不弹窗打扰用户
            if (!autoStart)
            {
                ChoiceWindow.Info(null, AppInfo.Name, Loc.F("{0} 已经在运行了。", AppInfo.Name));
            }

            Shutdown();
            return;
        }

        InitializeLogging();

        // 门锁要联网校验（国内访问 GitHub 常见 1~3 秒），而它后面的本地初始化与它互不依赖。
        // 先把校验丢到后台线程开跑，本地初始化在同一段时间里并行做完，最后再等结论——
        // 启动耗时由「网络 + 本地」变成「两者取大」，等于把本地那一段省掉。
        var gateTask = Task.Run(SurviveGate.Verify);

        RunSecuritySelfCheck();

        // 上一次自动更新的收尾：清掉残留的 .new / .new.zip / .old，再把失败标记读走并翻译成中文。
        // 顺序不能反：有失败标记时要先让用户看见它，并跳过本次自动检查（刚失败过，立刻再弹一次没意义）。
        LauncherUpdater.CleanupStaleFiles();
        var updateFailure = LauncherUpdater.TakePendingFailureNote();

        // 注册表里的自启项指向旧路径（程序被挪过目录）时顺手改正，已经正确就一个字节都不动
        AutoStartManager.RepairIfStale();

        // 上次运行如果是崩溃 / 被强杀，退出清理来不及跑，补丁包会留在盘上；启动时兜底抹掉
        CleanupStalePatch();

        // 下面全是本地初始化：读配置、铺主题与字体资源、读联机配置、扫扩展目录。
        // 既不联网也不建窗口，正好塞进等门锁的这段时间里并行完成。
        ThemeService.Initialize(SettingsStore.Current.ThemeMode, SettingsStore.Current.Accent);

        // 日志目录不无限增长：按高级设置里的保留天数清理旧日志（0 表示不自动清理）
        var logKeepDays = SettingsStore.Current.LogRetentionDays;
        if (logKeepDays > 0) Log.Cleanup(logKeepDays);

        // 字体与圆角也走资源覆盖：界面用 DynamicResource 引用，改设置时能实时生效
        AppearanceService.Apply();

        // 按时间自动切换明暗主题：开着定时就在启动时先落到当前时段该有的明暗
        ThemeScheduleService.Start();

        MultiplayerSettingsStore.Load();

        // 扩展：把界面层实际存在的图标登记给核心（清单校验要用），再扫一遍扩展目录。
        // 全程只读文件、只读 JSON，不加载任何程序集、不执行任何代码、不写盘、不联网。
        // 真正渲染在主页 / 设置页进入时再各取一次快照。
        ExtensionIcons.RegisterAvailable(SvgIconLoader.AvailableKeys());
        ExtensionStore.Reload();

        // 未处理异常写进日志并提示，不让界面直接崩掉；必须在任何窗口创建前挂好
        DispatcherUnhandledException += OnUnhandledException;

        // 门锁联网校验还在后台跑，先把主窗口对象创建出来（真正显示仍在放行之后）：
        // XAML 加载与本地外观初始化可以和等网络的时间重叠，启动更快。
        var window = new MainWindow();
        MainWindow = window;

        // 门锁（严格模式）：必须联网校验通过才放行——读到 false 拦住，**读不到（断网 / 被墙 / 超时）也拦住**。
        // 读不到时会自动再试一轮，最坏等待 = 轮数 × 单次超时（见 SurviveGate.Verify）。
        var verdict = gateTask.GetAwaiter().GetResult();

        if (!verdict.Allowed)
        {
            BlockOnSurviveGate(verdict, talkative: !autoStart);
            Shutdown();
            return;
        }

        Log.Info(Loc.T("门锁校验通过，继续启动"));

#if DEBUG
        SelfCheck.Run();
#endif

        // 托盘先建好：自启模式全靠它把主窗口叫出来
        InitializeTray(window);

        // 自启拉起且托盘可用时只驻留托盘，用户点托盘图标或菜单里的「显示主窗口」才打开界面；
        // 托盘不可用时没人能唤起窗口，那就退化为正常显示，免得用户以为程序没启动
        var stayInTray = autoStart && TrayAvailable;

        if (stayInTray)
        {
            // 这时先不初始化背景音乐，等用户真把主窗口叫出来再放（见 ShowMainWindow）
            Log.Info(Loc.T("以开机自启方式启动，只驻留托盘，不显示主窗口"));
        }
        else
        {
            if (autoStart) Log.Warn(Loc.T("自启模式下系统托盘不可用，改为直接显示主窗口"));

            // 背景音乐：设置里开着就随程序启动自动播放。MediaPlayer 绑 UI 线程，所以在这里初始化
            BgmPlayer.Initialize();
            window.Show();

            // 截图自检模式下安静处理，不弹任何窗口，免得打断截图。
            var quiet = false;
#if DEBUG
            quiet = DebugCapture.TryReadPath(e.Args, out _);
#endif

            // 自动检查启动器更新：让出一轮消息循环再弹窗，那时弹窗才有 owner，位置和焦点才正常。
            // 自启驻留托盘时不检查（上面那个分支），截图自检模式也不打扰。
            // 「新手教程」的一次性提示排在更新检查之后：两个窗口不会叠在一起（首次运行向导那条路见 MainWindow）。
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                await LauncherUpdateFlow.StartupCheckAsync(window, updateFailure, silenced: quiet);

                if (!quiet) window.ShowTutorialHintOnce();
            }));

#if DEBUG
            // 调试期自动截图（--capture-home <png 路径> [--capture-size 宽x高]）：等界面渲染、动效收敛后截一帧，截完直接退出
            if (DebugCapture.TryReadPath(e.Args, out var capturePath))
                DebugCapture.Attach(window, capturePath!, e.Args);
#endif
        }
    }

    // ————— 门锁（远程开关）—————
    /// <summary>
    /// 显示门锁提示并留日志。自启驻留托盘时只记日志、不弹窗，避免开机时打扰用户
    /// （与「已有实例」那处的安静退出保持一致）。
    /// 「读到 false」和「读不到配置」都走这里，但提示词不同，免得让用户把网络问题误当成版本被停用。
    /// </summary>
    private static void BlockOnSurviveGate(SurviveGate.GateVerdict verdict, bool talkative)
    {
        var headline = verdict.Undetected ? Loc.T("未能验证启动授权，已禁用启动") : SurviveGate.BlockedMessage;

        var reason = verdict.Undetected
            ? Loc.F("原因：{0} 都读不到配置（断网 / 被墙 / 超时）", SurviveGate.SourcesText)
            : verdict.State!.Describe();

        var hint = verdict.Undetected
            ? Loc.T("请确认网络可用后重新打开；若一直如此，请联系域管理员。")
            : Loc.T("如果这与你的版本无关，请联系域管理员。");

        Log.Warn(Loc.F("门锁拦截启动：{0}（错误代码 {1}；{2}）", headline, SurviveGate.ErrorCode, reason));

        if (!talkative) return;

        ChoiceWindow.Ask(null, Loc.T("启动已暂停"), headline,
            Loc.F("错误代码：{0}\n{1}\n\n{2}", SurviveGate.ErrorCode, reason, hint),
            new ChoiceOption(Loc.T("退出"), "exit", ButtonTone.Danger));
    }

    // ————— 系统托盘 —————

    /// <summary>
    /// 初始化托盘图标（自己用 Shell_NotifyIcon 实现，见 <see cref="TrayIcon"/>）。
    /// 注册失败时保持 <see cref="TrayAvailable"/> 为 false，主窗口关闭即退出。
    /// </summary>
    private void InitializeTray(MainWindow window)
    {
        try
        {
            var tray = new TrayIcon($"{AppInfo.Name} · {MultiplayerHub.Summary}");

            if (!tray.IsAvailable)
            {
                tray.Dispose();
                Log.Warn(Loc.T("系统托盘不可用，主窗口关闭时直接退出"));
                return;
            }

            tray.LeftClick += () => ShowMainWindow(window);
            tray.ContextMenuRequested += point => ShowTrayMenu(window, point);

            _trayMenu = BuildTrayMenu(window);
            _tray = tray;
            TrayAvailable = true;

            MultiplayerHub.StateChanged += OnMultiplayerStateChanged;
            GameSessionHub.GameExited += OnGameExited;

            // 换语言后托盘菜单与悬浮提示也要跟着换：菜单项文案在构建时取一次，重建最省事（菜单很小）
            Loc.Changed += OnLanguageChanged;
            UpdateTrayTooltip();

            Log.Info(Loc.T("系统托盘已就绪"));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("初始化系统托盘失败：{0}", ex.Message));
            _tray = null;
            TrayAvailable = false;
        }
    }

    private ContextMenu BuildTrayMenu(MainWindow window)
    {
        var menu = new ContextMenu();

        var show = new MenuItem { Header = Loc.T("显示主窗口") };
        show.Click += (_, _) => ShowMainWindow(window);

        // 托盘里直接启动 / 停止当前实例：关着窗口也能一键开局
        var launch = new MenuItem { Header = Loc.T("启动游戏") };
        launch.Click += (_, _) => ToggleLaunch(window);

        var toggle = new MenuItem { Header = Loc.T("连接联机") };
        toggle.Click += async (_, _) => await ToggleMultiplayerAsync(window);

        // 最近启动过的实例：托盘直接启动，不必先打开主窗口再切换当前实例
        var recent = new MenuItem { Header = Loc.T("最近实例") };

        var exit = new MenuItem { Header = Loc.T("退出程序") };
        exit.Click += (_, _) => window.RequestExit();

        menu.Items.Add(show);
        menu.Items.Add(launch);
        menu.Items.Add(recent);
        menu.Items.Add(toggle);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);

        // 每次弹出前刷新文案：反映连接状态，以及主窗口当前是不是还收着（自启驻留时没显示）
        menu.Opened += (_, _) =>
        {
            show.Header = window.IsVisible ? Loc.T("显示主窗口") : Loc.T("显示主窗口（当前未显示）");
            toggle.Header = MultiplayerHub.IsConnected || MultiplayerHub.IsBusy ? Loc.T("断开联机") : Loc.T("连接联机");

            var instance = InstanceManager.Current;
            var running = GameSessionHub.IsRunning;

            launch.Header = running
                ? Loc.T("停止游戏")
                : instance is null
                    ? Loc.T("启动游戏（还没有实例）")
                    : Loc.F("启动游戏：{0}", instance.Name);

            // 没有实例可启动，或者实例目录已经不可用时，别给一个点了只会报错的项
            launch.IsEnabled = running || instance is { IsValid: true };

            BuildRecentInstanceMenu(recent, window);
        };

        return menu;
    }

    /// <summary>
    /// 托盘里的启动 / 停止。多版本实例要先选版本，这时把主窗口叫出来再弹选择框，
    /// 免得选择框挂在一个看不见的宿主窗口上。
    /// </summary>
    private static async void ToggleLaunch(MainWindow window)
    {
        if (GameSessionHub.IsRunning)
        {
            GameSessionHub.Kill();
            return;
        }

        var instance = InstanceManager.Current;
        if (instance is null) return;

        if (instance.HasMultipleVersions) ShowMainWindow(window);

        // 启动失败时由 LaunchFailed 事件弹出自动诊断窗口，这里不再重复提示
        await GameSessionHub.TryLaunchPickedAsync(window, instance);
    }

    /// <summary>
    /// 把主窗口从托盘叫出来。自启驻留时是这里首次初始化背景音乐（设置里没启用就不会播放）；
    /// <see cref="BgmPlayer.Initialize"/> 幂等，重复调用没有副作用。
    /// </summary>
    private static void ShowMainWindow(MainWindow window)
    {
        window.ShowFromTray();
        BgmPlayer.Initialize();
    }

    private async Task ToggleMultiplayerAsync(MainWindow window)
    {
        var session = MultiplayerHub.Session;

        if (session.IsConnected || session.IsBusy)
        {
            await session.DisconnectAsync();
            return;
        }

        // 连接参数在联机页上填，托盘只负责把你带到那儿
        ShowMainWindow(window);
        window.SwitchToPage(NavPages.Multiplayer);

        ChoiceWindow.Info(window, Loc.T("连接联机"),
            Loc.T("请在「联机」页里选好组网方案、节点与房间名，然后点「连接」。"));
    }

    private void ShowTrayMenu(MainWindow window, Point devicePoint)
    {
        var menu = _trayMenu;
        if (menu is null) return;

        try
        {
            var point = ToDeviceIndependent(window, devicePoint);

            // 主窗口还没显示过（自启驻留托盘）时它不接 PresentationSource，不能当定位基准，
            // 这时留空 PlacementTarget，改按屏幕绝对坐标摆放
            menu.PlacementTarget = PresentationSource.FromVisual(window) is null ? null : window;
            menu.Placement = PlacementMode.AbsolutePoint;
            menu.HorizontalOffset = point.X;
            menu.VerticalOffset = point.Y;
            menu.IsOpen = true;
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("弹出托盘菜单失败：{0}", ex.Message));
        }
    }

    /// <summary>托盘坐标是设备像素，WPF 的菜单定位用的是设备无关单位，缩放屏上必须换算。</summary>
    private static Point ToDeviceIndependent(Visual visual, Point devicePoint)
    {
        try
        {
            var source = PresentationSource.FromVisual(visual);
            var matrix = source?.CompositionTarget?.TransformFromDevice;

            return matrix is null ? devicePoint : matrix.Value.Transform(devicePoint);
        }
        catch
        {
            return devicePoint;
        }
    }

    private static void BuildRecentInstanceMenu(MenuItem menu, MainWindow window)
    {
        menu.Items.Clear();

        var recent = InstanceManager.All
            .Where(instance => instance.LastLaunchedAt is not null)
            .OrderByDescending(instance => instance.LastLaunchedAt)
            .Take(5)
            .ToList();

        if (recent.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = Loc.T("还没有启动过的实例"), IsEnabled = false });
            return;
        }

        foreach (var instance in recent)
        {
            var captured = instance;
            var item = new MenuItem { Header = captured.Name };

            item.Click += async (_, _) =>
            {
                if (GameSessionHub.IsRunning)
                {
                    ShowMainWindow(window);
                    window.Dispatcher.Invoke(() => ChoiceWindow.Info(window, Loc.T("最近实例"),
                        Loc.T("游戏已经在运行中，请先停止当前游戏。")));
                    return;
                }

                InstanceStore.SetCurrent(captured);

                if (captured.HasMultipleVersions) ShowMainWindow(window);

                await GameSessionHub.TryLaunchPickedAsync(window, captured);
            };

            menu.Items.Add(item);
        }
    }

    private void OnMultiplayerStateChanged() => UpdateTrayTooltip();

    /// <summary>游戏退出提醒：窗口不在前台时通过托盘气泡告知本次游玩时长。</summary>
    private void OnGameExited(GameInstance instance, int? code, TimeSpan duration)
    {
        if (!SettingsStore.Current.NotifyOnGameExit) return;

        try
        {
            var minutes = (int)duration.TotalMinutes;
            var lengthText = minutes >= 60
                ? Loc.F("{0} 小时 {1} 分钟", minutes / 60, minutes % 60)
                : minutes >= 1
                    ? Loc.F("{0} 分钟", minutes)
                    : Loc.T("不足 1 分钟");

            var text = Loc.F("本次游玩 {0}。", lengthText);
            var tray = _tray;
            if (tray is null) return;

            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                tray.ShowBalloon(Loc.F("游戏已退出 · {0}", instance.Name), text)));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("显示游戏退出提示失败：{0}", ex.Message));
        }
    }

    /// <summary>换语言：重建托盘菜单（菜单项文案是构建时取的，改不回去）并刷新悬浮提示。</summary>
    private void OnLanguageChanged() => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
    {
        if (MainWindow is MainWindow window && _tray is not null) _trayMenu = BuildTrayMenu(window);
        UpdateTrayTooltip();
    }));

    private void UpdateTrayTooltip() => _tray?.SetTooltip($"{AppInfo.Name} · {MultiplayerHub.Summary}");


    /// <summary>
    /// 启动安全自检：调试器 / 可疑运行环境 / 程序本体完整性。
    /// 移植自旧版 HMOL_QT/anti_debug.py 的 verify_runtime_integrity(strict=False) + get_self_hash()，
    /// 与旧版行为一致：只写日志告警，绝不因为检测到调试器之类就退出。
    /// </summary>
    private static void RunSecuritySelfCheck()
    {
        try
        {
            var report = StartupSecurityCheck.Verify(strict: false);

            foreach (var note in report.Notes) Log.Info(Loc.F("[安全] {0}", note));
            foreach (var issue in report.Issues) Log.Warn(Loc.F("[安全] {0}", issue));

            if (IntegrityChecker.SelfPath is { } selfPath)
            {
                var hash = IntegrityChecker.SelfSha256();
                Log.Info(Loc.F("[安全] 程序文件：{0}，大小：{1:N0} 字节，", selfPath, IntegrityChecker.SelfSize()) +
                         $"SHA256：{(hash.Length == 0 ? Loc.T("计算失败") : hash)}");
            }
            else
            {
                Log.Warn(Loc.T("[安全] 取不到自身文件路径，跳过自身哈希"));
            }
        }
        catch (Exception ex)
        {
            // 自检本身出问题也不能拦住启动
            Log.Warn(Loc.F("[安全] 自检异常：{0}", ex.Message));
        }
    }

    private static void InitializeLogging()
    {
        Paths.Init();
        SettingsStore.Load();

        Logger = new Logger(Paths.Log, MaxLogFileSize, MaxLogFileCount, SettingsStore.Current.LogMinLevel);
        Log.Init(Logger);

        // 界面语言：日志、门锁、实例与界面文案都要查表，必须紧跟日志就绪之后初始化
        //（三个分支——提权任务 / 单实例退出 / 主流程——的日志都靠它按设置的语言输出）。
        // 开着「跟随系统」时按系统时区与区域判定，关了或判不出来才用设置里记的语言；
        // 之后在设置页切换走 Loc.SetLanguage，全界面即时生效。
        Loc.Init(SettingsStore.Current.Language, SettingsStore.Current.AutoLanguage);

        // 实例列表与四类插件包目录：界面与包管理都依赖这两步，放在日志就绪之后，载入结果才能落盘
        InstanceStore.Load();
        PackageTypes.EnsureDirectories();

        Log.Info(Loc.F("{0} 启动，数据目录：{1}", AppInfo.Name, Paths.Data));
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Fatal(Loc.T("界面线程未处理异常"), e.Exception);

        var choice = ChoiceWindow.Ask(null,
            Loc.F("{0} 遇到了一个问题", AppInfo.Name),
            e.Exception.Message,
            Loc.T("如果这个问题反复出现，可以点「修复」：把启动器配置重置为默认后自动重启（只动设置与布局方案，不碰实例、游戏与包）。"),
            DialogIcon.Error,
            new ChoiceOption(Loc.T("知道了"), "ok", ButtonTone.Solid),
            new ChoiceOption(Loc.T("修复"), "repair"));

        if (choice == "repair") RepairAndRestart();

        e.Handled = true;
    }

    /// <summary>
    /// 「修复」：把可能致崩的配置挪到带时间戳的备份目录（不删，便于找回），再重启启动器。
    /// 只动启动器自己的配置（<c>Settings.json</c> 与布局方案），不碰实例、游戏、包与背景素材。
    /// </summary>
    private void RepairAndRestart()
    {
        _repairing = true;

        try
        {
            var vault = Path.Combine(Paths.Data, $"Reset-{DateTime.Now:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(vault);

            if (File.Exists(Paths.SettingsFile))
                File.Move(Paths.SettingsFile, Path.Combine(vault, "Settings.json"));

            if (Directory.Exists(Paths.Layouts))
            {
                foreach (var file in Directory.EnumerateFiles(Paths.Layouts, "*.json"))
                    File.Move(file, Path.Combine(vault, Path.GetFileName(file)));
            }

            Log.Warn(Loc.F("[修复] 已重置启动器配置，原文件备份到：{0}", vault));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("[修复] 重置配置失败"), ex);
        }

        RestartSelf();
    }

    /// <summary>拉起一个新的启动器进程，然后结束当前进程。</summary>
    private void RestartSelf()
    {
        // 先让出单实例互斥量，否则新进程会判定「已经在运行」直接退出
        try { _singleInstanceMutex?.ReleaseMutex(); }
        catch (Exception ex) { Log.Warn(Loc.F("[修复] 释放单实例互斥量失败：{0}", ex.Message)); }

        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        try
        {
            var exe = Environment.ProcessPath;

            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe)
                });
            }
            else
            {
                Log.Warn(Loc.T("[修复] 取不到自身路径，无法自动重启，请手动打开启动器"));
            }
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("[修复] 重启启动器失败，请手动打开"), ex);
        }

        Shutdown();
    }

    /// <summary>设置页改日志级别后立即生效（无需重启）。</summary>
    public static void ApplyLogLevel()
    {
        if (Logger is not null) Logger.MinLevel = SettingsStore.Current.LogMinLevel;
    }

    /// <summary>
    /// 启动时兜底：上次若崩溃 / 被强杀，退出清理没来得及跑，补丁包与下载分片会留在盘上。
    /// 只认自己的固定文件名，不碰下载目录里的其他文件。
    /// </summary>
    private static void CleanupStalePatch()
    {
        // 新位置：启动器自己的缓存目录
        CleanupStalePatchIn(Path.Combine(Paths.Data, ".cache"));

        // 旧位置：默认下载目录与用户自定义下载目录，升级上来的机器可能还留着
        CleanupStalePatchIn(Paths.Downloads);

        var custom = SettingsStore.Current.DownloadDirectory;

        if (!string.IsNullOrWhiteSpace(custom)
            && !string.Equals(custom, Paths.Downloads, StringComparison.OrdinalIgnoreCase))
        {
            CleanupStalePatchIn(custom);
        }
    }

    private static void CleanupStalePatchIn(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;

            FileShredder.TryShred(Path.Combine(directory, Paths.PatchFileName));

            // 上次下载中断留下的分片与 ETag 记录
            foreach (var part in Directory.EnumerateFiles(directory, Paths.PatchFileName + ".part*"))
                FileShredder.TryShred(part);
        }
        catch
        {
            // 清理失败就算了，下次启动还会再来一次
        }
    }

    /// <summary>
    /// 供「导入配置」这类需要重建界面的操作调用：重启启动器，让新配置完整生效。
    /// </summary>
    public static void RestartForReload()
    {
        if (Current is App app) app.RestartSelf();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 先把联机侧收干净（断开引擎、停守护、关 HUD 与文件接收、停自建节点）
        MultiplayerHub.StateChanged -= OnMultiplayerStateChanged;
        GameSessionHub.GameExited -= OnGameExited;
        MultiplayerHub.Shutdown();

        try { _tray?.Dispose(); }
        catch (Exception ex) { Log.Warn(Loc.F("释放系统托盘失败：{0}", ex.Message)); }

        _tray = null;
        _trayMenu = null;
        TrayAvailable = false;

        ThemeScheduleService.Stop();

        // 彩蛋补丁还没装就退出：把下载到本机的补丁包抹掉，盘上不留副本
        EasterEgg.DiscardDownloaded();

        // 先停背景音乐再落盘：停播会释放媒体文件句柄
        BgmPlayer.Shutdown();

        // 走「修复」流程时配置已被清走，别再把内存里的旧值写回去
        if (!_repairing) SettingsStore.Save();

        ThemeService.Shutdown();
        Log.Info(Loc.F("{0} 退出", AppInfo.Name));
        Logger?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>
    /// 给对话框窗口套上启动器外壳（无系统标题栏 + 右上角自绘关闭按钮 + 顶部可拖动）。
    /// 自管外壳的窗口（主窗口、联机 HUD）在 XAML 里用 Style="{x:Null}" 显式退出。
    /// </summary>
    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window) return;

        // Style="{x:Null}" 留下的本地值就是 null，据此识别「自己管外壳」的窗口
        if (window.ReadLocalValue(FrameworkElement.StyleProperty) is null) return;

        // AllowsTransparency 与 WindowChrome 互斥，会直接抛异常
        if (window.AllowsTransparency) return;

        if (Application.Current?.TryFindResource("DialogWindow") is Style shell) window.Style = shell;

        // 低分辨率 / 高 DPI 兜底：所有对话框限制在屏幕工作区内，超出时自动收进并重新居中
        WindowScreenFit.FitAndRecenter(window);
    }
}
