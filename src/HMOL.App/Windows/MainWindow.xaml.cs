using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HMOL.App.Animation;
using HMOL.App.Controls;
using HMOL.App.Interop;
using HMOL.App.Layout;
using HMOL.App.Pages;
using HMOL.App.Services;
using HMOL.App.Theme;
using HMOL.Core.App;
using HMOL.Core.Appearance;
using HMOL.Core.Backup;
using HMOL.Core.Instances;
using HMOL.Core.Launch;
using HMOL.Core.Layout;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using HMOL.Core.Multiplayer;

namespace HMOL.App.Windows;

public partial class MainWindow : Window
{
    /// <summary>进入页面时每个内容块的错峰间隔与最大延迟。</summary>
    private const double StaggerStepMs = 22;
    private const double StaggerMaxDelayMs = 220;
    private const double EnterOffsetY = 16;

    /// <summary>页面缓存：同一页面在会话内只创建一次，切换时只切可见性。</summary>
    private readonly Dictionary<int, LauncherPage> _pages = new();

    /// <summary>页面最近使用顺序（越大越新），供离屏页面自动回收按 LRU 挑选。</summary>
    private readonly Dictionary<int, long> _pageLastUsed = new();

    private long _pageClock;

    /// <summary>可自定义的导航项：元素标识 → 实际控件。标识与 <see cref="LayoutElements"/> 一一对应。</summary>
    private readonly Dictionary<string, NavItem> _layoutTargets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>关于窗口。会话内只创建一次，重复点击时把已有窗口拉到前面。</summary>
    private AboutWindow? _aboutWindow;

    /// <summary>新手教程窗口。与关于窗口同样是会话内复用的一份实例。</summary>
    private TutorialWindow? _tutorialWindow;

    /// <summary>设置页的分类项，下标与 <c>Tag</c> 里的分类序号一一对应。</summary>
    private readonly NavItem[] _setupCategories;

    /// <summary>设置分组项（个性化 / 更新与下载 / 联机 / 其他 / 语言 / 高级），按下标与 <see cref="SetupGroupCategories"/> 对齐。</summary>
    private readonly NavItem[] _setupGroups;

    /// <summary>设置分组栏顶部的「菜单」项，对应右侧的设置小主页。</summary>
    private readonly NavItem _setupGroupMenu;

    /// <summary>联机页的分类项（组网 / 大厅 / 对端 / 引擎日志），下标与 <c>Tag</c> 一一对应。</summary>
    private readonly NavItem[] _mpCategories;

    /// <summary>实例管理页的子页项（原版备份 / 实例列表 / 包管理 / 存档管理 / 备份管理 / 工具与清理），下标与 <c>Tag</c> 一一对应。</summary>
    private readonly NavItem[] _instMgrCategories;

    private readonly bool _ready;
    private int _currentPage = -1;
    private bool _glassEnabled;
    private bool _suppressNavCheck;

    /// <summary>离开设置页再回来时接着显示哪个分类。状态放在窗口里，页面只按指令渲染。</summary>
    private int _setupCategory;

    /// <summary>程序化改分类选中态时挡掉 Checked，不然会「选中 → 事件 → 再选中」地转圈。</summary>
    private bool _suppressSetupCategory;

    /// <summary>离开联机页再回来时接着显示哪个分类。</summary>
    private int _mpCategory;

    /// <summary>程序化改联机分类选中态时挡掉 Checked。</summary>
    private bool _suppressMpCategory;

    /// <summary>进入设置页之前停留的页面，供侧栏「返回」用。</summary>
    private int _pageBeforeSettings = NavPages.Home;

    /// <summary>进入联机页之前停留的页面，供侧栏「返回」用。</summary>
    private int _pageBeforeMultiplayer = NavPages.Home;

    /// <summary>实例管理当前停在哪个子页（每次从主导航进入都回到「实例列表」）。</summary>
    private int _instMgrCategory;

    /// <summary>程序化改实例管理子页选中态时挡掉 Checked。</summary>
    private bool _suppressInstMgrCategory;

    /// <summary>进入实例管理页之前停留的页面，供子侧栏「返回」用。</summary>
    private int _pageBeforeInstanceManager = NavPages.Home;

    /// <summary>用户明确要求退出（托盘菜单 / 程序自身收尾），此时才允许真正关闭窗口。</summary>
    private bool _exitRequested;

    /// <summary>背景音乐是被「游戏启动」临时暂停的：游戏退出后要接着放。</summary>
    private bool _bgmPausedForGame;

    /// <summary>上一刻游戏是否在运行，用来识别启动 / 退出这两个跳变。</summary>
    private bool _gameWasRunning;

    /// <summary>本次游戏会话是否由启动器自动隐藏 / 最小化了窗口，退出时据此恢复。</summary>
    private bool _autoHiddenForGame;
    private bool _autoMinimizedForGame;

    /// <summary>全局热键钩子：窗口句柄销毁前记得解挂并注销热键。</summary>
    private HwndSource? _hotkeySource;
    private IntPtr _hotkeyHandle;
    private bool _hotkeyShow;
    private bool _hotkeyGame;

    public MainWindow()
    {
        InitializeComponent();
        WindowScreenFit.Fit(this);
        ApplySavedWindowPlacement();
        _ready = true;

        // 设置分类项按 Tag 顺序抓成表：切分类时按下标同步选中态，不必写一堆 if
        // 顺序 = 侧栏里的排列（分组标题不参与）：个性化 → 更新与下载 → 联机 → 其他 → 语言 → 高级
        _setupCategories =
        [
            SetupCatAppearance,
            SetupCatHome,
            SetupCatBackground,
            SetupCatMusic,
            SetupCatLayout,
            SetupCatSites,
            SetupCatWeatherCity,
            SetupCatExtensions,
            SetupCatUpdate,
            SetupCatNickname,
            SetupCatLook,
            SetupCatAutoStart,
            SetupCatGamePath,
            SetupCatAbout,
            SetupCatLanguage,
            SetupCatAdvanced,
            SetupCatPerformance,
        ];

        _setupGroups =
        [
            SetupGroupPersonal,
            SetupGroupUpdate,
            SetupGroupMultiplayer,
            SetupGroupOther,
            SetupGroupLanguage,
            SetupGroupAdvanced,
        ];

        _setupGroupMenu = SetupGroupMenu;

        // 联机分类项按 Tag 顺序抓成表，理由与设置分类栏相同
        _mpCategories =
        [
            MpCatNetwork,
            MpCatHall,
            MpCatPeers,
            MpCatLog,
        ];

        // 实例管理子页项同理：顺序与侧栏的 Tag 对齐
        _instMgrCategories =
        [
            InstMgrCatOriginalBackups,
            InstMgrCatInstances,
            InstMgrCatPackages,
            InstMgrCatSaves,
            InstMgrCatBackups,
            InstMgrCatTools,
        ];

        foreach (var item in _instMgrCategories)
            item.PreviewMouseLeftButtonDown += OnInstanceManagerNavPreviewMouseDown;

        // 图标是资源引用，写错只会静默不显示；这里记一条自检日志，便于确认真的加载到了
        Log.Info(Loc.F("主窗口图标：{0}", (Icon is null ? Loc.T("未设置") : Loc.F("{0:0}×{1:0}", Icon.Width, Icon.Height))));

        // 侧栏搭好之后按启用方案落位（等价旧版 _apply_sidebar_state_to_widget）
        CollectLayoutTargets();
        ApplyLayout();

        // 透明度与界面缩放：设置已由 App 启动时载入，这里直接落地
        ApplyAppearance();

        // 自定义窗口标题与图标
        ApplyCustomization();

        PanBack.SizeChanged += (_, e) => RectForm.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);

        Loaded += (_, _) =>
        {
            SwitchToPage(NavPages.Home);
            ApplyBackground();

            // 联机功能是按需下载的：没装之前侧栏入口置灰
            RefreshMultiplayerNav();

            // 主题变了要重铺一次：压暗层取的是主题里的窗口底色，得跟着主题走
            ThemeService.ThemeChanged += ApplyBackground;

            // 启动音效：等窗口出来再播，避免和启动时的布局抖动叠在一起
            CustomizationService.PlaySound(SettingsStore.Current.StartupSoundFile);

            // 首次运行：等界面稳定后再判定并弹向导
            QueueFirstRunWizard();
        };

        Closed += (_, _) =>
        {
            ThemeService.ThemeChanged -= ApplyBackground;
            Loc.Changed -= OnLanguageChanged;
            GameSessionHub.StateChanged -= OnGameSessionStateChanged;
            GameSessionHub.LaunchFailed -= OnGameLaunchFailed;
            UnregisterHotkeys();
        };

        // 关闭按钮按托盘策略走：托盘可用时只收起窗口，真正退出由托盘菜单决定
        Closing += OnClosing;

        // 换语言：页面文案分两类——XAML 绑定（{loc:T}）能自己刷新，代码里取过一次的（列表行、状态标签）刷不回来。
        // 统一清掉页面缓存、重建当前页最省心，页面本来就支持随时重建。
        Loc.Changed += OnLanguageChanged;

        // 最小化或收起到托盘时停掉背景里的动图与视频，别白烧 CPU；回到前台再恢复
        StateChanged += (_, _) => UpdateBackgroundPause();
        IsVisibleChanged += (_, _) => UpdateBackgroundPause();

        // 鼠标离开窗口时让节日装饰的视差平滑回中，避免停在偏移位置
        MouseLeave += (_, _) => FestivalView.SetPointer(0, 0);

        // 游戏启动后把背景视频与背景音乐也停掉，把 CPU / GPU 让给游戏；退出后再恢复
        GameSessionHub.StateChanged += OnGameSessionStateChanged;
        GameSessionHub.LaunchFailed += OnGameLaunchFailed;
    }

    // ————— 窗口位置记忆 / 启动后窗口行为 —————
    /// <summary>按上次关闭时记住的位置与大小恢复主窗口；位置已不在任何屏幕内时只恢复大小。</summary>
    private void ApplySavedWindowPlacement()
    {
        var placement = SettingsStore.Current.WindowPlacement;
        if (placement is null || !placement.HasPlacement) return;

        if (placement.Width < MinWidth || placement.Height < MinHeight ||
            placement.Width > 10000 || placement.Height > 10000)
            return;

        var platformArea = WindowScreenFit.WorkArea;
        var maxWidth = Math.Max(MinWidth, platformArea.Width - 16);
        var maxHeight = Math.Max(MinHeight, platformArea.Height - 16);
        var width = Math.Min(placement.Width, maxWidth);
        var height = Math.Min(placement.Height, maxHeight);

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
        const double minVisible = 120;

        var visible = placement.Left + width >= virtualLeft + minVisible &&
                      placement.Left <= virtualRight - minVisible &&
                      placement.Top + height >= virtualTop + minVisible &&
                      placement.Top <= virtualBottom - minVisible;

        if (!visible)
        {
            Width = width;
            Height = height;
            return;
        }

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = placement.Left;
        Top = placement.Top;
        Width = width;
        Height = height;

        // 之前在高分辨率屏幕保存的大窗口挪到低分辨率屏幕时，保持在主屏可见范围内
        var overlapsPrimary =
            Left < platformArea.Right && Left + width > platformArea.Left &&
            Top < platformArea.Bottom && Top + height > platformArea.Top;
        if (overlapsPrimary)
        {
            Left = Math.Clamp(Left, platformArea.Left, Math.Max(platformArea.Left, platformArea.Right - width));
            Top = Math.Clamp(Top, platformArea.Top, Math.Max(platformArea.Top, platformArea.Bottom - height));
        }

        if (placement.Maximized) WindowState = WindowState.Maximized;
    }

    /// <summary>关闭时记住窗口位置、大小与最大化状态（下次启动恢复）。</summary>
    internal void SaveWindowPlacement()
    {
        try
        {
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth, ActualHeight)
                : RestoreBounds;

            if (bounds.Width < MinWidth || bounds.Height < MinHeight)
                bounds = new Rect(Left, Top, ActualWidth, ActualHeight);

            if (double.IsNaN(bounds.Left) || double.IsInfinity(bounds.Left) ||
                double.IsNaN(bounds.Top) || double.IsInfinity(bounds.Top) ||
                bounds.Width <= 0 || bounds.Height <= 0)
                return;

            SettingsStore.Current.WindowPlacement = new WindowPlacementSettings
            {
                HasPlacement = true,
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
                Maximized = WindowState == WindowState.Maximized
            };
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("保存窗口位置失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 游戏启动 / 退出时按设置处理启动器窗口：启动后最小化或收起到托盘，退出后按需恢复。
    /// </summary>
    private void SyncLaunchWindowBehavior()
    {
        var running = GameSessionHub.IsRunning;

        if (running && !_gameWasRunning)
        {
            _gameWasRunning = true;
            var behavior = SettingsStore.Current.AfterLaunchWindowBehavior;

            if (behavior == LaunchWindowBehavior.Minimize && WindowState != WindowState.Minimized)
            {
                WindowState = WindowState.Minimized;
                _autoMinimizedForGame = true;
            }
            else if (behavior == LaunchWindowBehavior.MinimizeToTray && IsVisible)
            {
                if (App.TrayAvailable)
                {
                    Hide();
                    _autoHiddenForGame = true;
                }
                else
                {
                    WindowState = WindowState.Minimized;
                    _autoMinimizedForGame = true;
                }
            }

            return;
        }

        if (running || !_gameWasRunning) return;

        _gameWasRunning = false;

        if (!SettingsStore.Current.RestoreWindowAfterGameExit)
        {
            _autoHiddenForGame = false;
            _autoMinimizedForGame = false;
            return;
        }

        if (_autoHiddenForGame)
        {
            _autoHiddenForGame = false;
            ShowFromTray();
        }

        if (_autoMinimizedForGame)
        {
            _autoMinimizedForGame = false;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
    }

    /// <summary>启动失败：汇总检查与日志线索，弹出可复制的自动诊断窗口。</summary>
    private void OnGameLaunchFailed(GameInstance instance, string error)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnGameLaunchFailed(instance, error)));
            return;
        }

        _ = ShowLaunchDiagnosisAsync(instance, error);
    }

    private async Task ShowLaunchDiagnosisAsync(GameInstance instance, string error)
    {
        string text;

        try
        {
            text = await Task.Run(() => LaunchDiagnosisService.Build(instance, error));
        }
        catch (Exception ex)
        {
            text = Loc.F("生成诊断信息失败：{0}", ex.Message);
        }

        var owner = IsVisible ? this : null;
        var choice = ChoiceWindow.Ask(owner, Loc.T("启动失败自动诊断"),
            Loc.F("「{0}」启动失败。", instance.Name), text, DialogIcon.Warn,
            new ChoiceOption(Loc.T("复制诊断信息"), "copy"),
            new ChoiceOption(Loc.T("前往体检"), "health", ButtonTone.Solid),
            new ChoiceOption(Loc.T("知道了"), "ok"));

        if (choice == "copy")
        {
            try
            {
                Clipboard.SetText(text);
                ChoiceWindow.Info(owner, Loc.T("启动失败自动诊断"), Loc.T("诊断信息已复制到剪贴板。"));
            }
            catch (Exception ex)
            {
                ChoiceWindow.Warn(owner, Loc.T("启动失败自动诊断"), Loc.F("复制失败：{0}", ex.Message));
            }
        }
        else if (choice == "health")
        {
            OpenHealthForInstance(instance);
        }
    }

    /// <summary>
    /// 首次运行向导：必须等主窗口完全显示之后再弹，让出一轮消息循环。
    /// 在构造函数或 Loaded 里直接 ShowDialog，向导没有 Owner，会跑到屏幕正中抢焦点，像野弹窗。
    ///
    /// <para>
    /// 判定：没跑过向导 且 一个实例都没有。原设计里的第三条「设置里没记过游戏目录」在 HMOL 不适用——
    /// 游戏目录只存在于实例上（<see cref="GameInstance.GameDir"/>），设置里没有对应字段。
    /// </para>
    ///
    /// <para>
    /// 任一条不成立时顺手把标记补上：老用户升级上来时该字段是新增的、值为 false，
    /// 不补的话他哪天把实例全删了，判定会突然成立，向导就会在一个用了半年的老用户面前弹出来。
    /// </para>
    /// </summary>
    private void QueueFirstRunWizard()
        => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
        {
            var settings = SettingsStore.Current;

            var isFirstRun = !settings.FirstRunCompleted && InstanceStore.All.Count == 0;

            if (!isFirstRun)
            {
                if (!settings.FirstRunCompleted)
                {
                    settings.FirstRunCompleted = true;
                    SettingsStore.Save();
                }

                return;
            }

            // 首次启动、向导之前：先提示补齐 7-Zip 组件（缺失时可跳过，不影响单机）
            await RequiredFilesFlow.EnsureSevenZipOnStartupAsync(this);

            new ConfigWizardWindow { Owner = this }.ShowDialog();

            // 向导结束后再提一次教程入口（向导走完才会记下 FirstRunCompleted，见 ShowTutorialHintOnce）
            ShowTutorialHintOnce();
        }));

    // ————— 关闭与托盘 —————

    /// <summary>从托盘恢复窗口。</summary>
    internal void ShowFromTray()
    {
        Show();

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        Activate();
        Log.Info(Loc.T("已从系统托盘恢复主窗口"));
    }

    /// <summary>真正退出程序（托盘菜单「退出程序」）。</summary>
    internal void RequestExit()
    {
        _exitRequested = true;
        Close();

        // 配了关闭音效就留一点时间让它播出来，否则直接退出
        if (CustomizationService.PlaySound(SettingsStore.Current.ShutdownSoundFile))
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Application.Current.Shutdown();
            };
            timer.Start();
            return;
        }

        Application.Current.Shutdown();
    }

    /// <summary>按设置应用自定义窗口标题与图标（设置页改完直接调这里，不用重启）。</summary>
    internal void ApplyCustomization()
    {
        var settings = SettingsStore.Current;

        var title = string.IsNullOrWhiteSpace(settings.WindowTitle) ? AppInfo.Name : settings.WindowTitle!;

        Title = title;
        LabTitleAppName.Text = title;

        var icon = CustomizationService.LoadIcon(settings.WindowIconFile) ?? DefaultIcon;

        Icon = icon;
        ImgTitleIcon.Source = icon;
    }

    /// <summary>内置图标：没配自定义图标、或自定义图标读不出来时回退到它。</summary>
    private static ImageSource? _defaultIcon;

    private static ImageSource DefaultIcon
        => _defaultIcon ??= new BitmapImage(new Uri("pack://application:,,,/HMOL;component/Assets/AppIcon.ico"));

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        SaveWindowPlacement();

        if (_exitRequested) return;

        // 没有托盘就无法恢复窗口，这时关窗即退出（ShutdownMode 是 OnExplicitShutdown，必须自己收尾）
        if (!App.TrayAvailable)
        {
            _exitRequested = true;
            Dispatcher.InvokeAsync(() => Application.Current.Shutdown());
            return;
        }

        switch (SettingsStore.Current.CloseAction)
        {
            case CloseAction.Exit:
                e.Cancel = true;
                ScheduleExitWithSound();
                break;

            case CloseAction.MinimizeToTray:
                e.Cancel = true;
                MinimizeToTray();
                break;

            default: // CloseAction.Ask：每次问用户一次，不默认最小化
                e.Cancel = true;
                AskThenApplyCloseAction();
                break;
        }
    }

    /// <summary>
    /// 弹窗问用户这次要「最小化到托盘」还是「直接退出」。
    /// 勾选「下次默认这样」会把本次选择固定下来（设置页里的三个选项依然可改）。
    /// 关掉弹窗（点右上角 × 或 Esc）视为取消，主窗口保持打开。
    /// </summary>
    private void AskThenApplyCloseAction()
    {
        var (choice, remember) = ChoiceWindow.AskWithRemember(this,
            Loc.T("关闭 HMOL"),
            Loc.T("要把 HMOL 最小化到系统托盘（继续在后台运行），还是直接退出？"),
            Loc.T("勾选「下次默认这样」会记住本次选择，之后可在「设置 → 窗口与音效」里改回或换一种。"),
            DialogIcon.Question,
            Loc.T("下次默认这样"),
            new ChoiceOption(Loc.T("最小化到托盘"), "tray"),
            new ChoiceOption(Loc.T("直接退出"), "exit", ButtonTone.Solid));

        switch (choice)
        {
            case "tray":
                if (remember) SetCloseAction(CloseAction.MinimizeToTray);
                MinimizeToTray();
                break;

            case "exit":
                if (remember) SetCloseAction(CloseAction.Exit);
                ScheduleExitWithSound();
                break;

            // null（关掉弹窗）→ 取消，什么都不做
        }
    }

    /// <summary>记住关闭行为（下次点 × 不再询问）。</summary>
    private static void SetCloseAction(CloseAction action)
    {
        if (SettingsStore.Current.CloseAction == action) return;

        SettingsStore.Current.CloseAction = action;
        SettingsStore.Save();
    }

    /// <summary>
    /// 收起到托盘只是 <c>Hide()</c>，WindowState 仍是 Normal，必须连可见性一起判断。
    /// 背景动画还会在「性能模式 / 背景仅主页播放」且当前不在主页时一起暂停，省得在别的页面空转。
    /// </summary>
    private void UpdateBackgroundPause()
    {
        var windowPaused = WindowState == WindowState.Minimized || !IsVisible || GameSessionHub.IsRunning;
        var settings = SettingsStore.Current;
        var homeOnly = settings.PerformanceMode || settings.PauseBackgroundOutsideHome;
        var page = _currentPage < 0 ? NavPages.Home : _currentPage;

        BackgroundView.SetPaused(windowPaused || (homeOnly && page != NavPages.Home));
        FestivalView.SetPaused(windowPaused);
    }

    /// <summary>设置页切换「节日特效」开关后立即生效：装饰层重读设置并启停。</summary>
    internal void RefreshFestivalEffects() => FestivalView.Refresh();

    /// <summary>设置页切换性能模式 / 背景仅主页播放后立即生效：重铺背景（去掉模糊）并按新规则决定是否暂停。</summary>
    internal void RefreshPerformanceSettings()
    {
        ApplyBackground();
        UpdateBackgroundPause();
    }

    /// <summary>游戏进程状态变化可能在后台线程触发，切回 UI 线程再改资源状态。</summary>
    private void OnGameSessionStateChanged()
    {
        if (Dispatcher.CheckAccess())
        {
            SyncGameResourcePause();
            SyncLaunchWindowBehavior();
        }
        else
        {
            Dispatcher.InvokeAsync(() =>
            {
                SyncGameResourcePause();
                SyncLaunchWindowBehavior();
            });
        }
    }

    /// <summary>游戏运行时暂停背景视频与背景音乐，退出后恢复（只恢复自己暂停过的那一份）。</summary>
    private void SyncGameResourcePause()
    {
        UpdateBackgroundPause();

        if (GameSessionHub.IsRunning)
        {
            if (BgmPlayer.IsPlaying)
            {
                _bgmPausedForGame = true;
                BgmPlayer.Pause();
            }

            return;
        }

        if (!_bgmPausedForGame) return;

        _bgmPausedForGame = false;

        if (SettingsStore.Current.Bgm.Enabled) BgmPlayer.Resume();
    }

    /// <summary>收起到系统托盘：取消本次关闭，只把窗口藏起来，程序继续在后台运行。</summary>
    private void MinimizeToTray()
    {
        Hide();
        Log.Info(Loc.T("主窗口已收起到系统托盘（要退出请用托盘菜单）"));
    }

    /// <summary>
    /// 走「带关闭音效的退出」路径。<see cref="RequestExit"/> 会再调一次 <c>Close()</c>，
    /// 若直接在当前 Closing 处理里调就重入了，所以挪到下一轮消息循环再执行。
    /// </summary>
    private void ScheduleExitWithSound()
        => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(RequestExit));

    /// <summary>页面编号 → 每页独立背景用的标识。</summary>
    internal static string PageKey(int page) => page switch
    {
        NavPages.Instances => "instances",
        NavPages.InstanceManager => "packages",
        NavPages.Multiplayer => "multiplayer",
        NavPages.Download => "download",
        NavPages.Log => "log",
        NavPages.Settings => "settings",
        _ => "home"
    };

    /// <summary>按设置重铺整窗背景（含轮播编排与当前页的独立背景）。设置页改完直接调这里，不用重启。</summary>
    internal void ApplyBackground()
    {
        var page = _currentPage < 0 ? NavPages.Home : _currentPage;
        var key = PageKey(page);

        string? over = null;

        if (SettingsStore.Current.Background.PageOverrides.TryGetValue(key, out var configured)
            && BackgroundService.ResolveExistingFile(configured) is not null)
        {
            over = configured;
        }

        BackgroundView.ApplyFromSettings(over);
        ApplySimpleBackdrop(page);
    }

    /// <summary>
    /// 简洁模式的主页没什么元素撑场，底纹换成更明显的渐变；其他页面与默认模式仍用原来的窗口底纹。
    /// 设了壁纸时背景层会把整块盖住，这里不必再判断有没有壁纸。
    /// </summary>
    private void ApplySimpleBackdrop(int page)
    {
        var simple = page == NavPages.Home && SettingsStore.Current.HomeMode == HomeMode.Simple;

        PanForm.SetResourceReference(
            Panel.BackgroundProperty,
            simple ? "Brush.SimpleBackdrop" : "Brush.WindowBackground");
    }

    /// <summary>鼠标视差：把光标在主窗口里的归一化位置（−1..1）交给背景层与节日装饰层。</summary>
    private void OnRootMouseMove(object sender, MouseEventArgs e)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        var position = e.GetPosition(this);
        var nx = position.X / ActualWidth * 2 - 1;
        var ny = position.Y / ActualHeight * 2 - 1;

        // 节日装饰的轻微联动独立于背景壁纸视差开关，始终可用
        FestivalView.SetPointer(nx, ny);

        if (!SettingsStore.Current.Background.Parallax || SettingsStore.Current.PerformanceMode) return;

        BackgroundView.SetParallax(nx, ny);
    }

    /// <summary>
    /// 按设置应用主窗口透明度与界面缩放（设置页改完直接调这里，不用重启）。
    /// 缩放用 <see cref="LayoutTransform"/>：参与布局计算，滚动 / 命中测试 / 弹窗都由 WPF 统一换算，
    /// 不会像 RenderTransform 那样只改显示、留着错位的点击热区。
    /// </summary>
    internal void ApplyAppearance()
    {
        var settings = SettingsStore.Current;

        Opacity = Math.Clamp(settings.WindowOpacity, Settings.MinWindowOpacity, Settings.MaxWindowOpacity);

        var scale = Math.Clamp(settings.UiScale, Settings.MinUiScale, Settings.MaxUiScale);

        // 1.0 时清掉变换（等价于不动），避免整棵可视树白白挂一层 ScaleTransform
        RootGrid.LayoutTransform = Math.Abs(scale - 1.0) < 0.001
            ? null
            : new ScaleTransform(scale, scale);
    }

    // ————— 界面布局 —————

    /// <summary>按元素清单把可自定义的导航项抓成表；标识与控件名字在清单里定义，不各写一份。</summary>
    private void CollectLayoutTargets()
    {
        _layoutTargets.Clear();

        foreach (var info in LayoutElements.All)
        {
            if (FindName(info.ControlName) is NavItem item) _layoutTargets[info.Id] = item;
            else Log.Warn(Loc.F("布局元素「{0}」找不到控件 {1}，本次跳过", info.Id, info.ControlName));
        }
    }

    /// <summary>
    /// 按启用方案重排 / 显隐 / 重命名左侧导航，并落位主页控件的自由定位。
    /// 布局编辑器与设置页改完直接调这里。
    /// </summary>
    internal void ApplyLayout()
    {
        LayoutStore.EnsureLoaded(LayoutElements.Ids);

        var scheme = LayoutStore.Active;
        ApplyScheme(scheme);
        ApplyHomeScheme(scheme);
    }

    /// <summary>把方案里的主页控件坐标应用到主页（主页还没创建时跳过，创建时再补上）。</summary>
    private void ApplyHomeScheme(LayoutScheme scheme)
    {
        if (_pages.TryGetValue(NavPages.Home, out var page) && page is PageHome home) home.ApplyHomeLayout(scheme);
    }

    /// <summary>
    /// 应用一套方案。顺序只在各自的分组容器内调整（页面导航 / 底部「关于」），
    /// 隐藏的导航项留在可视树上只设 Collapsed —— 与旧版「隐藏仍占位」的做法一致。
    /// </summary>
    private void ApplyScheme(LayoutScheme scheme)
    {
        foreach (var containerName in LayoutElements.ContainerNames)
        {
            if (FindName(containerName) is not Panel host) continue;

            host.Children.Clear();

            // 清单里的顺序 = 默认顺序。
            // 方案里的顺序 = 用户在布局编辑器里调过的顺序，优先照它摆；
            // 方案里没有的项（例如升级后新加进来的「新手教程」）按默认顺序插回它该在的位置——
            // 不能一律丢到末尾，否则「新手教程」会跑到「关于」下面去。
            var canonical = LayoutElements.All
                .Where(info => string.Equals(info.ContainerName, containerName, StringComparison.Ordinal))
                .Select(info => info.Id)
                .ToList();

            var planned = new List<(LayoutElementInfo Info, LayoutItem? Layout)>();
            var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var layoutItem in scheme.Items)
            {
                var info = LayoutElements.Find(layoutItem.ElementId);
                if (info is null || !string.Equals(info.ContainerName, containerName, StringComparison.Ordinal)) continue;
                if (!placed.Add(info.Id)) continue;

                planned.Add((info, layoutItem));
            }

            foreach (var info in LayoutElements.All)
            {
                if (!string.Equals(info.ContainerName, containerName, StringComparison.Ordinal)) continue;
                if (!placed.Add(info.Id)) continue;

                var index = canonical.IndexOf(info.Id);
                var at = planned.FindIndex(entry => canonical.IndexOf(entry.Info.Id) > index);

                planned.Insert(at < 0 ? planned.Count : at, (info, null));
            }

            foreach (var (info, layoutItem) in planned)
            {
                if (!_layoutTargets.TryGetValue(info.Id, out var item)) continue;

                ApplyItem(item, info, layoutItem);
                host.Children.Add(item);
            }

#if DEBUG
            // 自检：这里会把容器的子项清空重建，任何「写进了 XAML 却忘了登记进 LayoutElements」的项
            // 都会在启动时被静默删掉。把最终落位的项记进日志，漏登记时一眼能看出来。
            Log.Info(Loc.F("侧栏自检：{0} = {1}", containerName,
                string.Join(", ", host.Children.OfType<NavItem>()
                    .Select(child => _layoutTargets.FirstOrDefault(pair => ReferenceEquals(pair.Value, child)).Key ?? "?")
                    .Where(key => key != "?"))));
#endif
        }
    }

    private static void ApplyItem(NavItem item, LayoutElementInfo info, LayoutItem? layoutItem)
    {
        item.Text = string.IsNullOrWhiteSpace(layoutItem?.DisplayName) ? info.DisplayName : layoutItem!.DisplayName!;

        // 不可隐藏的元素（设置页是布局编辑器的入口）即便被手工改过的方案标成隐藏也不隐藏，免得用户把自己锁在外面
        var hidden = layoutItem is not null && !layoutItem.Visible;
        item.Visibility = hidden && info.CanHide ? Visibility.Collapsed : Visibility.Visible;

        item.ToolTip = item.Text;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var handle = new WindowInteropHelper(this).Handle;
        _glassEnabled = WindowInterop.TryExtendFrameIntoClientArea(handle);

        if (_glassEnabled)
        {
            // 渲染层允许 Alpha 通道通过，外圈留白才能透出桌面并显示自绘投影
            var source = HwndSource.FromHwnd(handle);
            if (source is not null) source.CompositionTarget.BackgroundColor = Colors.Transparent;
            Log.Info(Loc.T("窗口已启用玻璃化，边缘投影正常显示"));
        }
        else
        {
            // 无法玻璃化时退化为纯色窗口并去掉留白，避免出现黑边
            PanBack.Margin = new Thickness(0);
            RootGrid.SetResourceReference(Panel.BackgroundProperty, "Surface.Window");
            Log.Warn(Loc.T("系统未启用 DWM 合成，窗口退化为纯色模式"));
        }

        // 全局热键：Ctrl+Alt+H 显示主窗口，Ctrl+Alt+G 启动 / 停止当前游戏
        _hotkeyHandle = handle;
        _hotkeySource = HwndSource.FromHwnd(handle);
        _hotkeySource?.AddHook(HotkeyWndProc);
        RefreshGlobalHotkeys();
    }

    /// <summary>按设置注册 / 注销全局热键；设置页切换开关或改快捷键后调用。</summary>
    internal void RefreshGlobalHotkeys()
    {
        if (_hotkeyHandle == IntPtr.Zero) return;

        UnregisterHotkeys();

        var settings = SettingsStore.Current;
        if (!settings.EnableGlobalHotkeys) return;

        // 设置里存的快捷键格式坏了就退回默认的 Ctrl+Alt+H / Ctrl+Alt+G，保证热键始终可用
        if (!HotkeyBinding.TryParse(settings.HotkeyShowWindow, out var showBinding, out _))
            HotkeyBinding.TryParse("Ctrl+Alt+H", out showBinding, out _);

        if (!HotkeyBinding.TryParse(settings.HotkeyToggleGame, out var gameBinding, out _))
            HotkeyBinding.TryParse("Ctrl+Alt+G", out gameBinding, out _);

        if (showBinding is null || gameBinding is null) return;

        _hotkeyShow = GlobalHotkeys.Register(_hotkeyHandle, GlobalHotkeys.IdShowWindow, showBinding);
        _hotkeyGame = GlobalHotkeys.Register(_hotkeyHandle, GlobalHotkeys.IdToggleGame, gameBinding);

        if (!_hotkeyShow && !_hotkeyGame)
        {
            Log.Warn(Loc.F("全局热键注册失败：{0} / {1} 可能已被其它程序占用",
                showBinding.Display, gameBinding.Display));
        }
        else
        {
            Log.Info(Loc.F("全局热键已注册：显示窗口 {0}，启动/停止游戏 {1}",
                _hotkeyShow ? showBinding.Display : Loc.T("失败"),
                _hotkeyGame ? gameBinding.Display : Loc.T("失败")));
        }
    }

    private void UnregisterHotkeys()
    {
        if (_hotkeyHandle == IntPtr.Zero) return;

        if (_hotkeyShow) GlobalHotkeys.Unregister(_hotkeyHandle, GlobalHotkeys.IdShowWindow);
        if (_hotkeyGame) GlobalHotkeys.Unregister(_hotkeyHandle, GlobalHotkeys.IdToggleGame);

        _hotkeyShow = false;
        _hotkeyGame = false;

        if (_hotkeySource is not null)
        {
            _hotkeySource.RemoveHook(HotkeyWndProc);
            _hotkeySource = null;
        }
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != GlobalHotkeys.WmHotkey) return IntPtr.Zero;

        var id = wParam.ToInt32();

        if (id == GlobalHotkeys.IdShowWindow)
        {
            handled = true;
            ShowFromTray();
        }
        else if (id == GlobalHotkeys.IdToggleGame)
        {
            handled = true;
            ToggleGameFromHotkey();
        }

        return IntPtr.Zero;
    }

    private async void ToggleGameFromHotkey()
    {
        if (GameSessionHub.IsRunning)
        {
            GameSessionHub.Kill();
            return;
        }

        var instance = InstanceManager.Current;
        if (instance is null) return;

        // 启动失败时 GameSessionHub 会触发 LaunchFailed，由自动诊断弹窗统一提示
        await GameSessionHub.TryLaunchPickedAsync(this, instance);
    }

    // ————— 导航 —————

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressNavCheck) return;
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!int.TryParse(tag, out var page)) return;

        // 从主导航点「实例管理」总是先回到实例列表；子页内跳转走 SelectInstanceManagerCategory
        if (page == NavPages.InstanceManager && _currentPage != page) _instMgrCategory = 0;

        SwitchToPage(page);
    }

    /// <summary>切换到指定页面。页面实例会被缓存，切换时只切可见性并触发进入动画。</summary>
    public void SwitchToPage(int page)
    {
        // 每次导航都复核一次：用户可能刚在「下载」页装好联机功能
        RefreshMultiplayerNav();

        if (_currentPage == page) return;

        var target = GetPage(page);
        var previous = CurrentPage;
        if (ReferenceEquals(previous, target)) return;

        var from = _currentPage;

        previous?.OnLeave();
        if (previous is not null) previous.Visibility = Visibility.Collapsed;

#if DEBUG
        // 自检：页面退出时应当用 StopWhere 把自己的动画收干净（键带页面前缀），
        // 这里记一下还剩哪些正在运行的动画，便于确认没有留下永久运行的动画。
        if (previous is not null)
        {
            var leftover = string.Join(", ", AnimationEngine.RunningKeys);
            Log.Info(Loc.F("页面自检：离开「{0}」后仍在运行的动画", previous.GetType().Name) +
                     (leftover.Length == 0 ? Loc.T("：无") : $"：{leftover}"));
        }
#endif

        // 记下是从哪个页面进的设置 / 联机 / 实例管理，它们侧栏里的「返回」要回到那儿
        if (page == NavPages.Settings && from >= 0) _pageBeforeSettings = from;
        if (page == NavPages.Multiplayer && from >= 0) _pageBeforeMultiplayer = from;
        if (page == NavPages.InstanceManager && from >= 0) _pageBeforeInstanceManager = from;

        // 每次进设置页都从「分组列表」开始，不直接落到上次的分类
        if (page == NavPages.Settings && from != NavPages.Settings) _setupLevel = 0;

        _currentPage = page;
        SyncNavSelection(page);
        ApplySidebarMode(page);

        // 实例管理：先复核原版备份锁定状态；未配置时只能停在「原版备份」子页
        if (page == NavPages.InstanceManager)
        {
            if (IsInstanceManagerLocked) _instMgrCategory = 0;
            RefreshInstanceManagerLockState();
        }

        // 实例管理：先按窗口记的子页号把对应子页亮出来，再由页面的 OnEnter 播入场动画
        if (target is PageInstanceManager hub) hub.PrepareCategory(_instMgrCategory);

        // 每个页面可以有自己的背景（设置 → 主页背景 → 每页独立背景）
        ApplyBackground();
        UpdateBackgroundPause();

        Log.Info(Loc.F("切换到页面 {0}", page));

        target.Visibility = Visibility.Visible;
        target.OnEnter();
        RunEnterAnimation(target);

        _pageLastUsed[page] = ++_pageClock;
        TrimPageCache();
    }

    /// <summary>
    /// 离屏页面自动回收：按最近使用顺序回收不在当前页的缓存页面，压低长期使用的内存占用；
    /// 回收的页面下次进入时会按需重新创建。
    /// </summary>
    private void TrimPageCache()
    {
        var settings = SettingsStore.Current;
        if (!settings.RecycleHiddenPages) return;

        var keepHidden = Math.Clamp(settings.HiddenPageCacheLimit, 0, 6);

        while (_pages.Count > keepHidden + 1)
        {
            var victim = _pages.Keys
                .Where(key => key != _currentPage)
                .OrderBy(key => _pageLastUsed.TryGetValue(key, out var used) ? used : 0)
                .FirstOrDefault(-1);

            if (victim < 0) break;

            var page = _pages[victim];
            _pages.Remove(victim);
            _pageLastUsed.Remove(victim);

            page.Visibility = Visibility.Collapsed;
            page.OnDestroyed();
            PanContent.Children.Remove(page);

            Log.Info(Loc.F("已回收离屏页面 {0}", page.GetType().Name));
        }
    }

    /// <summary>当前显示的页面。给自检用。</summary>
    internal LauncherPage? CurrentPage
        => _currentPage >= 0 && _pages.TryGetValue(_currentPage, out var page) ? page : null;

    private LauncherPage GetPage(int page)
    {
        if (_pages.TryGetValue(page, out var cached)) return cached;

        LauncherPage created = page switch
        {
            NavPages.Instances => new PageInstances(),
            NavPages.InstanceManager => new PageInstanceManager(),
            NavPages.Multiplayer => new PageMultiplayer(),
            NavPages.Download => new PageDownload(),
            NavPages.Log => new PageLog(),
            NavPages.Settings => new PageSettings(),
            _ => new PageHome()
        };

        // 全部页面挂在同一个栅格上，靠可见性切换；Collapsed 的子元素不参与布局与渲染
        created.Visibility = Visibility.Collapsed;
        PanContent.Children.Add(created);

        // 主页控件可能带自由定位坐标，创建后立刻落位（此时还没量出尺寸，等首次布局时再算像素）
        if (created is PageHome home) home.ApplyHomeLayout(LayoutStore.Active);

        _pages[page] = created;
        _pageLastUsed[page] = ++_pageClock;
        return created;
    }

    /// <summary>语言切换在别的线程上也安全：统一排到界面线程再重建。</summary>
    private void OnLanguageChanged()
        => Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(RebuildForLanguage));

    /// <summary>
    /// 换语言后重建全部页面：不少文案是在页面创建时取过一次的（列表行、状态标签、按钮提示），
    /// 刷新不到已建好的实例上；清掉缓存重建最省事——页面本来就支持随时重建。
    /// </summary>
    private void RebuildForLanguage()
    {
        // 关于窗口是会话内复用的一份实例，关掉让用户要用时按新语言重开
        if (_aboutWindow is { IsLoaded: true }) _aboutWindow.Close();
        _aboutWindow = null;

        // 教程窗口同理
        if (_tutorialWindow is { IsLoaded: true }) _tutorialWindow.Close();
        _tutorialWindow = null;

        var page = _currentPage < 0 ? NavPages.Home : _currentPage;

        foreach (var cached in _pages.Values)
        {
            // 补一次 OnLeave：让页面按约定把自己的动画收干净，动画键都带页面前缀
            cached.OnLeave();

            // 再通知页面彻底销毁：退订静态事件、停轮询，否则旧页面会被这些引用一直拖着
            cached.OnDestroyed();

            PanContent.Children.Remove(cached);
        }

        _pages.Clear();
        _pageLastUsed.Clear();

        // SwitchToPage 对「已经停在当前页」直接返回，这里先把游标清掉，强制它整条流程重走一遍
        _currentPage = -1;
        SwitchToPage(page);

        Log.Info(Loc.F("界面语言已切到 {0}，页面已重建", Loc.Current));
    }

    /// <summary>
    /// 联机功能是按需下载的整包：装好之前侧栏「联机」置灰，鼠标悬停给出原因；
    /// 装好后自动恢复，不需要重启。
    /// </summary>
    private void RefreshMultiplayerNav()
    {
        var ready = RuntimeBundle.IsInstalled;

        if (NavMultiplayer.IsEnabled == ready) return;

        NavMultiplayer.IsEnabled = ready;
        NavMultiplayer.Opacity = ready ? 1 : 0.4;
        NavMultiplayer.ToolTip = ready ? null : Loc.T("联机功能尚未安装，请先到「下载」页安装。");
    }

    /// <summary>把侧栏选中态同步到当前页面。</summary>
    private void SyncNavSelection(int page)
    {
        _suppressNavCheck = true;

        NavHome.IsChecked = page == NavPages.Home;
        NavInstanceManager.IsChecked = page == NavPages.InstanceManager;
        NavMultiplayer.IsChecked = page == NavPages.Multiplayer;
        NavDownload.IsChecked = page == NavPages.Download;
        NavLog.IsChecked = page == NavPages.Log;
        NavSettings.IsChecked = page == NavPages.Settings;

        _suppressNavCheck = false;
    }

    // ————— 设置页的分类侧栏（两级：分组 → 分类） —————

    /// <summary>每一组包含哪些分类（下标与侧栏 Tag 一致）：个性化 / 更新与下载 / 联机 / 其他 / 语言 / 高级。</summary>
    private static readonly int[][] SetupGroupCategories =
    [
        [0, 1, 2, 3, 4, 5, 6, 7, 10],
        [8],
        [9],
        [11, 12, 13],
        [14],
        [15, 16]
    ];

    /// <summary>侧栏当前停在哪一层：0 = 分组列表，1 = 某一组的分类列表。</summary>
    private int _setupLevel;

    /// <summary>当前展开的分组下标。</summary>
    private int _setupGroup;

    private bool _suppressSetupGroup;

    /// <summary>分类归到哪一组。</summary>
    private static int GroupOfCategory(int category) => category switch
    {
        <= 7 => 0,
        8 => 1,
        9 => 2,
        10 => 0,
        14 => 4,
        >= 15 => 5,
        _ => 3
    };

    /// <summary>
    /// 在设置页 / 联机页 / 实例管理页用各自的分类栏顶替主导航栏，切到别的页面再换回来。
    /// 设置页分两级：先只列六个分组，点进某组才显示该组的分类。
    /// </summary>
    private void ApplySidebarMode(int page)
    {
        var inSetup = page == NavPages.Settings;
        var inMultiplayer = page == NavPages.Multiplayer;
        var inInstanceManager = page == NavPages.InstanceManager;

        ShowSidebarPanel(PanSetupGroups, inSetup && _setupLevel == 0);
        ShowSidebarPanel(PanSetupNav, inSetup && _setupLevel == 1);
        ShowSidebarPanel(PanMultiplayerNav, inMultiplayer);
        ShowSidebarPanel(PanInstanceManagerNav, inInstanceManager);
        ShowSidebarPanel(PanSidebarNav, !inSetup && !inMultiplayer && !inInstanceManager);

        if (inInstanceManager) SyncInstanceManagerCategorySelection();

        if (!inSetup) return;

        SyncSetupGroupSelection();
        SyncSetupCategorySelection();

        // 内容区永远只留一张卡可见：停在分组层时显示「设置」小主页（小贴士 + 常用入口），
        // 否则 16 张卡会叠着全部显示（又长又卡，这就是之前那个显示问题）。
        var settings = GetPage(NavPages.Settings) as PageSettings;

        if (_setupLevel == 0) settings?.ShowHome();
        else settings?.SwitchCategory(_setupCategory);
    }

    /// <summary>切侧栏面板的显隐；从折叠变可见时淡入一下，别硬闪。</summary>
    private static void ShowSidebarPanel(UIElement panel, bool visible)
    {
        var appeared = visible && panel.Visibility != Visibility.Visible;

        panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        if (!appeared) return;

        panel.Opacity = 0;
        AnimationEngine.Start($"sidebar:{panel.GetHashCode()}", 0, 1, 150, Ease.OutFluent, value => panel.Opacity = value);
    }

    private void OnSetupCategoryChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressSetupCategory) return;
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!int.TryParse(tag, out var index)) return;

        SelectSetupCategory(index);
    }

    private void OnSetupGroupChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressSetupGroup) return;
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!int.TryParse(tag, out var group)) return;

        EnterSetupGroup(group, null);
    }

    /// <summary>分组栏的「菜单」：回到设置页的小主页，不离开设置页。</summary>
    private void OnSetupGroupMenuChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressSetupGroup) return;

        _setupLevel = 0;
        ApplySidebarMode(NavPages.Settings);
    }

    /// <summary>分类列表里的「返回」：退回分组列表，不离开设置页。</summary>
    private void OnSetupCategoryBackClick(object sender, RoutedEventArgs e)
    {
        if (sender is NavItem item) item.IsChecked = false;

        _setupLevel = 0;
        ApplySidebarMode(NavPages.Settings);
    }

    /// <summary>分组列表里的「返回」：离开设置页，回到进来之前停留的那一页。</summary>
    private void OnSetupBackClick(object sender, RoutedEventArgs e)
    {
        if (sender is NavItem item) item.IsChecked = false;

        SwitchToPage(_pageBeforeSettings);
    }

    /// <summary>展开某一组并选中它的某个分类（<paramref name="category"/> 为 null 时选该组第一个）。</summary>
    private void EnterSetupGroup(int group, int? category)
    {
        if (group < 0 || group >= SetupGroupCategories.Length) group = 0;

        _setupGroup = group;
        _setupLevel = 1;

        var categories = SetupGroupCategories[group];
        var index = category ?? (categories.Contains(_setupCategory) ? _setupCategory : categories[0]);

        ApplySetupCategoryFilter();
        ApplySidebarMode(NavPages.Settings);

        SelectSetupCategory(index);
    }

    /// <summary>只留当前分组里的分类项，其余折叠。</summary>
    private void ApplySetupCategoryFilter()
    {
        var visible = SetupGroupCategories[_setupGroup];

        for (var i = 0; i < _setupCategories.Length; i++)
            _setupCategories[i].Visibility = visible.Contains(i) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncSetupGroupSelection()
    {
        _suppressSetupGroup = true;

        _setupGroupMenu.IsChecked = _setupLevel == 0;

        for (var i = 0; i < _setupGroups.Length; i++)
            _setupGroups[i].IsChecked = _setupLevel == 1 && i == _setupGroup;

        _suppressSetupGroup = false;
    }

    private void SyncSetupCategorySelection()
    {
        _suppressSetupCategory = true;

        for (var i = 0; i < _setupCategories.Length; i++)
            _setupCategories[i].IsChecked = i == _setupCategory;

        _suppressSetupCategory = false;
    }

    /// <summary>切到某个分类：必要时先展开它所属的分组，再同步选中态并换卡片。</summary>
    internal void SelectSetupCategory(int index)
    {
        if (index < 0 || index >= _setupCategories.Length) index = 0;

        if (_setupLevel != 1 || GroupOfCategory(index) != _setupGroup)
        {
            EnterSetupGroup(GroupOfCategory(index), index);
            return;
        }

        _setupCategory = index;

        SyncSetupCategorySelection();
        (GetPage(NavPages.Settings) as PageSettings)?.SwitchCategory(index);
    }

    // ————— 联机页的分类侧栏 —————

    private void OnMultiplayerCategoryChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressMpCategory) return;
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!int.TryParse(tag, out var index)) return;

        SelectMultiplayerCategory(index);
    }

    /// <summary>侧栏「返回」：回到进联机页之前停留的那个页面。</summary>
    private void OnMultiplayerBackClick(object sender, RoutedEventArgs e)
    {
        if (sender is NavItem item) item.IsChecked = false;

        SwitchToPage(_pageBeforeMultiplayer);
    }

    /// <summary>切到联机页的某个分类：同步侧栏选中态，再让联机页换上对应的视图。</summary>
    internal void SelectMultiplayerCategory(int index)
    {
        if (index < 0 || index >= _mpCategories.Length) index = 0;
        _mpCategory = index;

        // 程序化改选中态同样会触发 Checked，这里挡掉避免回环
        _suppressMpCategory = true;

        for (var i = 0; i < _mpCategories.Length; i++)
            _mpCategories[i].IsChecked = i == index;

        _suppressMpCategory = false;

        (GetPage(NavPages.Multiplayer) as PageMultiplayer)?.SwitchCategory(index);
    }

    // ————— 实例管理页的子侧栏 —————

    private bool IsInstanceManagerLocked => !BackupService.HasAnyOriginalBackup();

    private void OnInstanceManagerNavPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_instMgrCategories is null || sender is not NavItem item) return;

        var index = Array.IndexOf(_instMgrCategories, item);
        if (index <= 0 || !IsInstanceManagerLocked) return;

        e.Handled = true;
        RefreshInstanceManagerLockState();
        SyncInstanceManagerCategorySelection();
        PromptOriginalBackupRequired(index);
    }

    private void OnInstanceManagerCategoryChecked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _suppressInstMgrCategory) return;
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!int.TryParse(tag, out var index)) return;

        if (index > 0 && IsInstanceManagerLocked)
        {
            RefreshInstanceManagerLockState();
            SyncInstanceManagerCategorySelection();
            PromptOriginalBackupRequired(index);
            return;
        }

        SelectInstanceManagerCategory(index);
    }

    private void PromptOriginalBackupRequired(int index)
    {
        var name = _instMgrCategories is not null && index > 0 && index < _instMgrCategories.Length
            ? _instMgrCategories[index].Text
            : Loc.T("该功能");

        var choice = ChoiceWindow.Ask(this, Loc.T("请先配置原版文件备份"),
            Loc.F("使用「{0}」前，请先配置原版文件备份。", name),
            Loc.T("请先在「原版备份」页面选择原版游戏目录完成备份；任意一份原版备份配置完成后，其他实例管理功能才会解锁。"),
            new ChoiceOption(Loc.T("去配置"), "go", ButtonTone.Solid),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice == "go") SelectInstanceManagerCategory(0);
    }

    /// <summary>刷新实例管理子侧栏的锁定状态：未配置原版备份时，除「原版备份」外全部置灰并提示。</summary>
    internal void RefreshInstanceManagerLockState()
    {
        if (_instMgrCategories is null) return;

        var locked = IsInstanceManagerLocked;
        var tip = Loc.T("请先配置原版文件备份后才能使用此功能");

        for (var i = 0; i < _instMgrCategories.Length; i++)
        {
            var item = _instMgrCategories[i];
            var itemLocked = locked && i > 0;
            item.Opacity = itemLocked ? 0.4 : 1.0;
            item.ToolTip = itemLocked ? tip : null;
        }

        if (locked && _currentPage == NavPages.InstanceManager && _instMgrCategory != 0)
            SelectInstanceManagerCategory(0);
    }

    /// <summary>子侧栏「返回」：回到进实例管理之前停留的那个页面。</summary>
    private void OnInstanceManagerBackClick(object sender, RoutedEventArgs e)
    {
        if (sender is NavItem item) item.IsChecked = false;

        SwitchToPage(_pageBeforeInstanceManager);
    }

    /// <summary>
    /// 切到实例管理的某个子页（实例列表 / 包管理 / 存档管理 / 备份管理 / 工具与清理）：
    /// 同步子侧栏选中态，再让页面换上对应视图。不在实例管理页时先切进去。
    /// </summary>
    internal void SelectInstanceManagerCategory(int index)
    {
        if (_instMgrCategories is null || _instMgrCategories.Length == 0) return;

        if (index < 0 || index >= _instMgrCategories.Length) index = 0;
        if (index > 0 && IsInstanceManagerLocked) index = 0;

        if (_currentPage != NavPages.InstanceManager)
        {
            _instMgrCategory = index;
            SwitchToPage(NavPages.InstanceManager);
            return;
        }

        _instMgrCategory = index;

        SyncInstanceManagerCategorySelection();
        (GetPage(NavPages.InstanceManager) as PageInstanceManager)?.SwitchCategory(index);
    }

    /// <summary>供实例卡片跳到「工具与清理」并对指定实例做一次完整体检。</summary>
    internal void OpenHealthForInstance(GameInstance instance)
    {
        if (_instMgrCategories is null || _instMgrCategories.Length == 0) return;

        const int healthCategory = 5;

        if (_currentPage == NavPages.InstanceManager)
        {
            SelectInstanceManagerCategory(healthCategory);
        }
        else
        {
            _instMgrCategory = healthCategory;
            SwitchToPage(NavPages.InstanceManager);
        }

        (GetPage(NavPages.InstanceManager) as PageInstanceManager)?.ShowHealthFor(instance);
    }

    /// <summary>供其它页面（如包管理里的「去选择实例」）跳到实例管理的指定子页。</summary>
    internal void OpenInstanceManager(int category = 0)
    {
        if (_instMgrCategories is null || _instMgrCategories.Length == 0) return;
        if (category < 0 || category >= _instMgrCategories.Length) category = 0;
        if (category > 0 && IsInstanceManagerLocked) category = 0;

        if (_currentPage == NavPages.InstanceManager)
        {
            SelectInstanceManagerCategory(category);
            return;
        }

        _instMgrCategory = category;
        SwitchToPage(NavPages.InstanceManager);
    }

    private void SyncInstanceManagerCategorySelection()
    {
        if (_instMgrCategories is null) return;

        _suppressInstMgrCategory = true;

        for (var i = 0; i < _instMgrCategories.Length; i++)
            _instMgrCategories[i].IsChecked = i == _instMgrCategory;

        _suppressInstMgrCategory = false;
    }

    // ————— 页面进入动画 —————

    /// <summary>页面内容错峰进入：逐块淡入并轻微上移。页面自己管入场动画时（见 <see cref="LauncherPage.HandlesEnterAnimation"/>）交给它。</summary>
    private static void RunEnterAnimation(LauncherPage page)
    {
        if (page.HandlesEnterAnimation) return;

        var host = FindStaggerHost(page.Content);
        var targets = host is not null
            ? host.Children.OfType<UIElement>().ToList()
            : new List<UIElement> { page };

        if (!AnimationEngine.IsEnabled)
        {
            foreach (var element in targets) element.Opacity = 1;
            return;
        }

        var index = 0;
        foreach (var element in targets)
        {
            if (element is not FrameworkElement target) continue;

            var offset = target.RenderTransform as TranslateTransform ?? new TranslateTransform();
            target.RenderTransform = offset;
            target.Opacity = 0;

            var delay = Math.Min(index * StaggerStepMs, StaggerMaxDelayMs);

            AnimationEngine.Start($"enter:{target.GetHashCode()}", 0, 1, 280, Ease.OutFluent, v =>
            {
                target.Opacity = v;
                offset.Y = EnterOffsetY * (1 - v);
            }, delayMs: delay);

            index++;
        }
    }

    /// <summary>沿单一子级链路向下找到第一个真正承载多个内容块的面板。</summary>
    private static Panel? FindStaggerHost(object? content)
    {
        while (content is not null)
        {
            if (content is Panel panel) return panel;

            content = content switch
            {
                ScrollViewer scrollViewer => scrollViewer.Content,
                Border border => border.Child,
                ContentControl contentControl => contentControl.Content,
                Decorator decorator => decorator.Child,
                _ => null
            };
        }

        return null;
    }

    // ————— 标题栏按钮 —————

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (IsInteractiveElement(e.OriginalSource as DependencyObject)) return;

        try { DragMove(); }
        catch { /* 鼠标已释放时 DragMove 会抛异常，忽略即可 */ }
    }

    private static bool IsInteractiveElement(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase) return true;
            source = source is Visual or Visual3D ? VisualTreeHelper.GetParent(source) : null;
        }

        return false;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => WindowState =
        WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 左侧导航「关于」：打开独立窗口。
    /// 该项单独分组，不影响主页面选中态；点击后主动取消自身选中，避免留下高亮。
    /// 窗口没关就复用，重复点击只把已有窗口激活到前台；关掉之后必须重建 ——
    /// 已关闭的窗口不能再 Show，否则会抛「关闭窗口后，无法设置可见性」。
    /// </summary>
    private void OnAboutNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is NavItem item) item.IsChecked = false;

        // 彩蛋：连点「关于」五次，联机页出现联机补丁的提示条
        EasterEgg.RegisterAboutClick();

        if (_aboutWindow is { IsLoaded: true })
        {
            if (_aboutWindow.WindowState == WindowState.Minimized)
                _aboutWindow.WindowState = WindowState.Normal;

            _aboutWindow.Activate();
            return;
        }

        _aboutWindow = new AboutWindow { Owner = this };
        _aboutWindow.Closed += (_, _) => _aboutWindow = null;
        _aboutWindow.Show();
        Log.Info(Loc.T("已打开关于窗口"));
    }

    /// <summary>打开新手教程窗口（与关于窗口同一套「会话内复用 + 关闭即置空」的写法）。</summary>
    private void OnTutorialNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is NavItem item) item.IsChecked = false;

        OpenTutorial();
    }

    /// <summary>打开（或把已有的拉到前面）新手教程窗口。</summary>
    internal void OpenTutorial()
    {
        if (_tutorialWindow is { IsLoaded: true })
        {
            if (_tutorialWindow.WindowState == WindowState.Minimized)
                _tutorialWindow.WindowState = WindowState.Normal;

            _tutorialWindow.Activate();
            return;
        }

        _tutorialWindow = new TutorialWindow { Owner = this };
        _tutorialWindow.Closed += (_, _) => _tutorialWindow = null;
        _tutorialWindow.Show();
        Log.Info(Loc.T("已打开新手教程窗口"));
    }

    /// <summary>
    /// 「新手教程」的运行期提示，**只在没提示过时弹一次**（点开或忽略都会记下，之后不再弹）。
    ///
    /// <para>
    /// 调用点排在启动时的更新检查、以及首次运行向导之后：避免几个窗口叠在一起。
    /// 首次运行向导还没走完时直接返回且不记标记——那种情况下向导本身就是引导，
    /// 这次不打扰，留给向导结束（会再调一次）或下次启动。
    /// </para>
    /// </summary>
    internal void ShowTutorialHintOnce()
    {
        var settings = SettingsStore.Current;

        if (settings.TutorialHintShown || !settings.FirstRunCompleted) return;

        settings.TutorialHintShown = true;
        SettingsStore.Save();

        var choice = ChoiceWindow.Ask(this, Loc.T("新手教程"),
            Loc.T("第一次用 HMOL？"),
            Loc.T("左下角有一个「新手教程」，逐个页面讲清了每个功能是干什么的，想加「一个文件夹里的两个版本」这类用法也在里面。随时可以从那里再打开。"),
            new ChoiceOption(Loc.T("看看教程"), "open", ButtonTone.Solid),
            new ChoiceOption(Loc.T("以后再说"), "later"));

        if (choice == "open") OpenTutorial();
    }
}
