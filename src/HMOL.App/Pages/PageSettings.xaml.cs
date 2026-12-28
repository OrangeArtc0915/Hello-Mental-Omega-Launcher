using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using HMOL.App.Animation;
using HMOL.App.Controls;
using HMOL.App.Layout;
using HMOL.App.Services;
using HMOL.App.Theme;
using HMOL.App.Windows;
using HMOL.App.Windows.Multiplayer;
using HMOL.Core.App;
using HMOL.Core.Appearance;
using HMOL.Core.Backup;
using HMOL.Core.Diagnostics;
using HMOL.Core.Extensions;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Layout;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using HMOL.Core.Multiplayer;
using HMOL.Core.Packages;
using HMOL.Core.Updater;
using HMOL.Core.Weather;

namespace HMOL.App.Pages;

/// <summary>播放列表里的一行。标题带上「文件不存在」的提示，省得用户对着列表纳闷为什么没声。</summary>
public sealed class BgmTrackRow
{
    public BgmTrackRow(int index, string path, bool isCurrent)
    {
        Index = index;
        FilePath = path;
        IsCurrent = isCurrent;

        var name = System.IO.Path.GetFileName(path);
        Title = File.Exists(path) ? name : Loc.F("{0}（文件不存在）", name);
    }

    public int Index { get; }

    /// <summary>曲目的绝对路径，界面上做悬停提示用。</summary>
    public string FilePath { get; }

    public string Title { get; }

    public bool IsCurrent { get; }
}

/// <summary>「点右上角 × 时」下拉框里的一项：把 <see cref="CloseAction"/> 包一层，好挂本地化文案。</summary>
public sealed record CloseActionOption(CloseAction Action, string DisplayName);

/// <summary>设置页「常用网站」列表里的一行。列表每次刷新时整份重建，因此不需要变更通知。</summary>
public sealed class SiteLinkSettingRow
{
    public SiteLinkSettingRow(int index, string name, string url)
    {
        Index = index;
        Name = name;
        Url = url;
    }

    public int Index { get; }

    public string Name { get; }

    public string Url { get; }
}

/// <summary>设置页「扩展模块」列表里的一行。列表每次刷新时整份重建，因此不需要变更通知。</summary>
public sealed class ExtensionRow
{
    public ExtensionRow(ExtensionInfo info)
    {
        Id = info.Id;
        Name = info.DisplayName;
        MetaText = info.MetaText;
        Description = info.Description;
        HasDescription = info.Description.Length > 0;

        IsEnabled = info.Status == ExtensionStatus.Enabled;
        StatusText = Loc.F("状态：{0}", info.StatusText);

        ErrorText = info.Error ?? string.Empty;
        HasError = ErrorText.Length > 0;

        ToggleTone = IsEnabled ? ButtonTone.Plain : ButtonTone.Solid;
        ToggleTip = IsEnabled ? Loc.T("停用这个扩展（主页上它的卡片会消失）") : Loc.T("启用这个扩展");

        // 无障碍（UIA）标识：同一行里三个按钮各不相同，读屏与自动化脚本都能定位
        EditId = $"{Id}:edit";
        ToggleId = $"{Id}:toggle";
        DeleteId = $"{Id}:delete";

        A11yName = $"{Name}，{MetaText}，{StatusText}";
        StatusA11yName = HasError ? $"{StatusText}，{ErrorText}" : StatusText;
        EditA11yName = Loc.F("编辑扩展 {0}", Name);
        ToggleA11yName = $"{ToggleTip}：{Name}";
        DeleteA11yName = Loc.F("删除扩展 {0}", Name);
    }

    /// <summary>扩展 ID（清单文件名），增删改都按它定位。</summary>
    public string Id { get; }

    public string Name { get; }

    public string MetaText { get; }

    public string Description { get; }

    public bool HasDescription { get; }

    public bool IsEnabled { get; }

    public string StatusText { get; }

    public string ErrorText { get; }

    public bool HasError { get; }

    public ButtonTone ToggleTone { get; }

    public string ToggleTip { get; }

    public string EditId { get; }

    public string ToggleId { get; }

    public string DeleteId { get; }

    /// <summary>UIA（无障碍）读到的名字。</summary>
    public string A11yName { get; }

    /// <summary>UIA（无障碍）读到的状态。</summary>
    public string StatusA11yName { get; }

    public string EditA11yName { get; }

    public string ToggleA11yName { get; }

    public string DeleteA11yName { get; }
}

/// <summary>背景轮播清单里的一行。</summary>
public sealed class BackgroundRow
{
    public BackgroundRow(string fileName, bool isCurrent)
    {
        FileName = fileName;
        IsCurrent = isCurrent;
        Title = Path.GetFileName(fileName);
        Kind = BackgroundService.DescribeKind(BackgroundService.DetectKind(fileName));
    }

    public string FileName { get; }

    public string Title { get; }

    public string Kind { get; }

    public bool IsCurrent { get; }
}

/// <summary>「已导入壁纸」列表里的一行：可以是普通素材，也可以是壁纸包里的素材。</summary>
public sealed class WallpaperLibraryRow
{
    public WallpaperLibraryRow(string fileName, string title, string kind, bool isCurrent)
    {
        FileName = fileName;
        Title = title;
        Kind = kind;
        IsCurrent = isCurrent;
    }

    public string FileName { get; }

    public string Title { get; }

    public string Kind { get; }

    public bool IsCurrent { get; }
}

/// <summary>
/// 设置页。只做 <see cref="Settings"/> 里已有的字段：主题模式、强调色、窗口透明度、界面缩放、
/// 联机设置（昵称与游戏内 HUD）、天气城市、常用网站、主页背景、背景音乐。
/// 改动立即生效并自动保存。
/// </summary>
/// <summary>外观方案下拉框里的一项。</summary>
public sealed class AppearanceSchemeOption
{
    public required AppearanceScheme Scheme { get; init; }

    public string Display => $"{Scheme.Name}（{Scheme.SourceLabel}）";
}

/// <summary>设置搜索命中项。</summary>
public sealed class SettingsSearchResult
{
    public required int Index { get; init; }

    public required string Display { get; init; }
}

/// <summary>扫描本机游戏目录的一行结果。</summary>
public sealed class GameScanRow
{
    public required GameInstallCandidate Candidate { get; init; }

    public string Title => $"{GameKinds.DisplayName(Candidate.Kind)} · {Path.GetFileName(Candidate.Directory.TrimEnd('\\', '/'))}";

    public string Directory => Candidate.Directory;
}

/// <summary>设置页里倒计时事件的一行。</summary>
public sealed class CountdownSettingRow
{
    public required int Index { get; init; }

    public required string Text { get; init; }

    public required string DaysText { get; init; }
}

public partial class PageSettings : LauncherPage
{
    /// <summary>本页动画：键统一带 <c>set:</c> 前缀，离开页面时一次收干净。</summary>
    private readonly PageAnimator _anim = new("set:");

    /// <summary>程序化改滑块值时不要再回写设置。</summary>
    private bool _suppressSliderChanged;

    /// <summary>程序化改透明度 / 缩放滑块时不要再回写设置。</summary>
    private bool _suppressAppearanceChanged;

    /// <summary>
    /// 透明度 / 缩放控件是否都已创建。构造期 XAML 给滑块设 Minimum 会让值从 0 被夹到最小值，
    /// 从而触发 ValueChanged（此时标签可能还没建好），必须等构造结束才开始响应。
    /// </summary>
    private bool _appearanceReady;

    /// <summary>构造期与刷新期不让取色器滑块的事件回写（理由同 <see cref="_appearanceReady"/>）。</summary>
    private bool _suppressAccentPicker = true;

    /// <summary>刷新字体下拉框选中项时不触发切换事件。</summary>
    private bool _suppressFontChanged;

    /// <summary>刷新语言下拉框选中项时不触发切换事件。</summary>
    private bool _suppressLanguageChanged;

    /// <summary>刷新「点右上角 × 时」下拉框选中项时不触发切换事件。</summary>
    private bool _suppressCloseAction;

    private bool _suppressNicknameChanged;

    /// <summary>构造期与刷新期不让 HUD 透明度滑块的事件回写到配置。</summary>
    private bool _suppressHudOpacity;

    /// <summary>HUD 透明度滑块是否已经可以响应事件（构造收尾时才置位，理由同 <see cref="_appearanceReady"/>）。</summary>
    private bool _hudOpacityReady;

    /// <summary>
    /// 背景 / 音乐滑块是否已经可以响应事件。XAML 给 SldRotateInterval 设 Minimum=10 会把
    /// 值从 0 夹到 10，从而在 InitializeComponent 里触发 ValueChanged，此时后面的标签
    /// （如 LabRotateInterval）还没建好，必须等构造收尾才开始响应。
    /// </summary>
    private bool _sliderReady;

    private bool _suppressWeatherCityChanged;

    /// <summary>「检查启动器更新」正在进行时不允许重入。</summary>
    private bool _checkingUpdate;

    /// <summary>检查到的新版本。非空时按钮变成「下载并更新到 vX.Y.Z」或「打开下载页」。</summary>
    private LauncherUpdateInfo? _updateInfo;

    public PageSettings()
    {
        InitializeComponent();

        LabDataPath.Text = Paths.Data;
        LabExtensionsPath.Text = ExtensionStore.RootDirectory;
        PanSettingsSearchResults.Visibility = Visibility.Collapsed;

        // 入场计划：页头 → 各设置卡（延迟到 200ms 封顶，整体在 500ms 内）
        _anim.Group(0, HeaderSettings);
        _anim.Group(40,
            CardAppearance,
            CardLanguage,
            CardHome,
            CardBackground,
            CardMusic,
            CardLayout,
            CardSites,
            CardWeatherCity,
            CardExtensions,
            CardUpdate,
            CardNickname,
            CardLook,
            CardAutoStart,
            CardGamePath,
            CardAbout,
            CardAdvanced,
            CardPerformance);

        BuildAccentPresets();
        RefreshSelection();
        RefreshAppearance();
        RefreshAppearanceSchemes();
        RefreshAutoThemeSchedule();
        RefreshNickname();
        RefreshHudOpacity();
        RefreshMultiplayerAntiCheat();
        RefreshHudToggle();
        RefreshSakuraPanel();
        RefreshWeatherCity();
        RefreshSites();
        RefreshBackground();
        RefreshMusic();
        RefreshLayout();
        RefreshHomeMode();
        RefreshHomeContentToggles();
        RefreshExtraWidgets();
        RefreshLook();
        RefreshAutoStart();
        RefreshAllowSharedGameDir();
        BuildFontList();
        RefreshLanguage();
        RefreshAutoLanguage();
        RefreshCloseAction();
        BuildBackgroundPageList();
        RefreshExtensions();
        RefreshUpdate();
        RefreshAdvanced();
        RefreshPerformance();

        // 兜底：先只显示设置主页，避免任何路径下出现「所有卡片都可见」
        ShowHome();

        // 构造收尾：此时滑块与标签都建好了，之后才允许响应 ValueChanged（构造期的夹值事件必须忽略）
        _appearanceReady = true;
        _hudOpacityReady = true;
        _sliderReady = true;

        // 自动换曲、播放失败跳过等状态变化都要反映到界面
        BgmPlayer.StateChanged += OnBgmStateChanged;

        // HUD 可能在别处（联机页 / 托盘 / HUD 自己的 × 按钮）被开关，这里跟着刷新按钮状态
        MultiplayerHub.StateChanged += OnHubStateChanged;

        // 切换实例后，反作弊开关可能变成「已被实例锁定」，这里跟着刷新
        InstanceStore.Changed += OnStoreChanged;
    }

    public override void OnEnter()
    {
        RefreshSelection();
        RefreshAppearance();
        RefreshAppearanceSchemes();
        RefreshAutoThemeSchedule();
        RefreshNickname();
        RefreshHudOpacity();
        RefreshMultiplayerAntiCheat();
        RefreshHudToggle();
        RefreshSakuraPanel();
        RefreshWeatherCity();
        RefreshSites();
        RefreshBackground();
        RefreshMusic();
        RefreshLayout();
        RefreshHomeMode();
        RefreshHomeContentToggles();
        RefreshExtraWidgets();
        RefreshLook();
        RefreshAutoStart();
        RefreshCloseAction();

        // 扩展列表：只读一遍扩展目录（不执行任何扩展内容、不写盘）
        RefreshExtensions();
        RefreshUpdate();
        RefreshAdvanced();
        RefreshPerformance();

        // 首次进入时弹一次扩展模块的安全说明；排到本页入场动画之后再弹，别打断动效
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ShowExtensionNoticeOnce));

        _anim.Play();
    }

    /// <summary>离开页面时补一次落盘，避免改了昵称 / 城市没点保存就切走；同时收掉本页动画。</summary>
    public override void OnLeave()
    {
        CommitNickname();
        CommitWeatherCity();
        CommitExtraWidgets();
        CommitLook();
        CommitAdvancedNumbers();
        CommitAutoThemeTimes();

        _anim.Stop();
    }

    /// <summary>页面被丢弃时退掉本页挂的静态事件，否则旧页面会被它们一直引用着。</summary>
    public override void OnDestroyed()
    {
        BgmPlayer.StateChanged -= OnBgmStateChanged;
        MultiplayerHub.StateChanged -= OnHubStateChanged;
        InstanceStore.Changed -= OnStoreChanged;

        _anim.Stop();
    }

    /// <summary>本页自己管入场动画（见 <see cref="PageAnimator"/>）。</summary>
    public override bool HandlesEnterAnimation => true;

    // ————— 分类卡片 —————

    /// <summary>设置分类数量。窗口侧栏的分类项、下面的卡片表都按这个数对齐。</summary>
    private const int CategoryCount = 17;

    /// <summary>一个分类一张卡片，只给自检用。</summary>
    public override int SubViewCount => CategoryCount;

    /// <summary>
    /// 自检也走窗口那条路：选中态、侧栏切换、卡片显隐三件事一次全覆盖，测的就是用户真实点一下走的路。
    /// </summary>
    public override void SelectSubView(int index)
        => (Window.GetWindow(this) as MainWindow)?.SelectSetupCategory(index);

    /// <summary>
    /// 分类卡片同处一格，只把选中的那张显示出来，折叠的卡片不占布局。
    /// 侧栏的选中态由 <see cref="MainWindow"/> 负责，这里只管卡片本身。
    /// </summary>
    internal void SwitchCategory(int index)
    {
        if (index < 0 || index >= CategoryCount) index = 0;

        ShowOnly(Categories[index], index);
    }

    /// <summary>
    /// 设置主页：窗口侧栏停在「分组列表」这一层时显示（进来的默认视图、以及从分类点「返回分类」时）。
    /// 以前这一层会保留上次那张分类卡——它可能根本不属于当前分组，看着像跑错了地方。
    /// </summary>
    internal void ShowHome() => ShowOnly(CardSettingsHome, -1);

    /// <summary>一格里只留一张卡：其余折叠，目标卡需要时播放淡入 + 上移。</summary>
    private void ShowOnly(SurfaceCard card, int index)
    {
        foreach (var other in Categories)
        {
            if (!ReferenceEquals(other, card)) other.Visibility = Visibility.Collapsed;
        }

        if (!ReferenceEquals(CardSettingsHome, card)) CardSettingsHome.Visibility = Visibility.Collapsed;

        var alreadyShown = card.Visibility == Visibility.Visible;
        card.Visibility = Visibility.Visible;

        // 已经显示着的那张（同分类重复调用）不重放动画
        if (!alreadyShown) PlayCardEnter(card, index);

        // 换分类后回到顶部，否则会停在上一个分类的滚动位置
        ScrollCategory.ScrollToTop();
    }

    /// <summary>设置分类卡片，下标与窗口侧栏的分类序号一一对应。</summary>
    private SurfaceCard[] Categories =>
    [
        CardAppearance,
        CardHome,
        CardBackground,
        CardMusic,
        CardLayout,
        CardSites,
        CardWeatherCity,
        CardExtensions,
        CardUpdate,
        CardNickname,
        CardLook,
        CardAutoStart,
        CardGamePath,
        CardAbout,
        CardLanguage,
        CardAdvanced,
        CardPerformance,
    ];

    /// <summary>设置主页里的快捷入口：跳到对应分类（展开分组与选中态交给窗口）。</summary>
    private void OnSettingsHomeJumpClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!int.TryParse(tag, out var index)) return;

        (Window.GetWindow(this) as MainWindow)?.SelectSetupCategory(index);
    }

    /// <summary>换分类时给内容一点淡入 + 轻微上移，切换不至于太生硬。</summary>
    private void PlayCardEnter(SurfaceCard card, int index)
    {
        var offset = card.RenderTransform as TranslateTransform ?? new TranslateTransform();
        card.RenderTransform = offset;

        if (!AnimationEngine.IsEnabled)
        {
            card.Opacity = 1;
            offset.Y = 0;
            return;
        }

        AnimationEngine.Start($"set:switchFade:{index}", 0, 1, 170, Ease.OutFluent, value => card.Opacity = value);
        AnimationEngine.Start($"set:switchSlide:{index}", 10, 0, 170, Ease.OutFluent, value => offset.Y = value);
    }

    // ————— 高级：自动行为、清理与启动器维护 —————

    private bool _advancedReady;

    private void RefreshAdvanced()
    {
        if (ChkAutoBackupSaves is null) return;

        _advancedReady = false;
        var settings = SettingsStore.Current;

        ChkAutoBackupSaves.IsChecked = settings.AutoBackupSavesOnLaunch;
        ChkNotifyGameExit.IsChecked = settings.NotifyOnGameExit;
        ChkGlobalHotkeys.IsChecked = settings.EnableGlobalHotkeys;
        TxtSaveBackupKeep.Text = settings.SaveBackupKeepCount.ToString();
        TxtLogRetentionDays.Text = settings.LogRetentionDays.ToString();

        LabHotkeyShow.Text = NormalizeHotkeyDisplay(settings.HotkeyShowWindow, "Ctrl+Alt+H");
        LabHotkeyGame.Text = NormalizeHotkeyDisplay(settings.HotkeyToggleGame, "Ctrl+Alt+G");

        var backup = LauncherUpdater.RollbackBackupPath;
        BtnRollbackLauncher.IsEnabled = backup is not null;
        LabAdvancedInfo.Text = backup is not null
            ? Loc.F("找到上一版本备份：{0}。回滚后启动器会退出并自动换成该版本。", Path.GetFileName(backup))
            : Loc.T("当前没有可回滚的上一版本备份（完成一次启动器自动更新后会生成）。");

        LabAdvancedInfo.SetResourceReference(TextBlock.ForegroundProperty, "Text.Tertiary");
        _advancedReady = true;
    }

    /// <summary>高级页的操作结果统一写到卡片底部那行说明里，不额外弹窗打断。</summary>
    private void ShowNotice(string message, bool error)
    {
        if (LabAdvancedInfo is null) return;

        LabAdvancedInfo.Text = message;
        LabAdvancedInfo.SetResourceReference(TextBlock.ForegroundProperty,
            error ? "Status.Danger" : "Text.Secondary");
    }

    private void OnAdvancedCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!_advancedReady) return;

        var settings = SettingsStore.Current;
        settings.AutoBackupSavesOnLaunch = ChkAutoBackupSaves.IsChecked == true;
        settings.NotifyOnGameExit = ChkNotifyGameExit.IsChecked == true;
        settings.EnableGlobalHotkeys = ChkGlobalHotkeys.IsChecked == true;
        SettingsStore.Save();

        (Window.GetWindow(this) as MainWindow)?.RefreshGlobalHotkeys();
    }

    private static string NormalizeHotkeyDisplay(string? text, string fallback)
        => HotkeyBinding.TryParse(text, out var binding, out _) ? binding!.Display
            : HotkeyBinding.TryParse(fallback, out var back, out _) ? back!.Display : fallback;

    private void OnHotkeyShowClick(object sender, RoutedEventArgs e) => EditHotkey(showWindow: true);

    private void OnHotkeyGameClick(object sender, RoutedEventArgs e) => EditHotkey(showWindow: false);

    /// <summary>录制新的全局快捷键并立即重新注册；两个动作不允许绑同一个组合。</summary>
    private void EditHotkey(bool showWindow)
    {
        var owner = Window.GetWindow(this);
        var settings = SettingsStore.Current;
        var current = showWindow ? settings.HotkeyShowWindow : settings.HotkeyToggleGame;

        var binding = HotkeyInputWindow.Ask(owner,
            showWindow ? Loc.T("设置显示主窗口快捷键") : Loc.T("设置启动 / 停止游戏快捷键"),
            showWindow ? Loc.T("按下新的「显示主窗口」快捷键组合：") : Loc.T("按下新的「启动 / 停止游戏」快捷键组合："),
            Loc.T("需要至少包含 Ctrl / Alt / Shift / Win 中的一个修饰键，主按键支持字母、数字与 F1-F24。"),
            NormalizeHotkeyDisplay(current, showWindow ? "Ctrl+Alt+H" : "Ctrl+Alt+G"));

        if (binding is null) return;

        var other = showWindow ? settings.HotkeyToggleGame : settings.HotkeyShowWindow;
        var otherDisplay = NormalizeHotkeyDisplay(other, showWindow ? "Ctrl+Alt+G" : "Ctrl+Alt+H");

        if (string.Equals(binding.Display, otherDisplay, StringComparison.OrdinalIgnoreCase))
        {
            ChoiceWindow.Warn(owner, Loc.T("快捷键冲突"), Loc.T("两个全局快捷键不能使用同一个组合，请换一个。"));
            return;
        }

        if (showWindow) settings.HotkeyShowWindow = binding.Display;
        else settings.HotkeyToggleGame = binding.Display;

        SettingsStore.Save();
        (owner as MainWindow)?.RefreshGlobalHotkeys();
        RefreshAdvanced();

        Log.Info(Loc.F("全局快捷键已更新：显示窗口 {0}，启动/停止游戏 {1}",
            NormalizeHotkeyDisplay(settings.HotkeyShowWindow, "Ctrl+Alt+H"),
            NormalizeHotkeyDisplay(settings.HotkeyToggleGame, "Ctrl+Alt+G")));
    }

    private void OnAdvancedNumberLostFocus(object sender, RoutedEventArgs e)
    {
        CommitAdvancedNumbers();
        RefreshAdvanced();
    }

    /// <summary>落盘高级页的两个数字输入框；离开设置页时也补一次，避免没失焦就切走。</summary>
    private bool CommitAdvancedNumbers()
    {
        if (!_advancedReady || TxtSaveBackupKeep is null || TxtLogRetentionDays is null) return false;

        var settings = SettingsStore.Current;
        var changed = false;

        if (int.TryParse(TxtSaveBackupKeep.Text.Trim(), out var keep) && keep != settings.SaveBackupKeepCount)
        {
            settings.SaveBackupKeepCount = keep;
            changed = true;
        }

        if (int.TryParse(TxtLogRetentionDays.Text.Trim(), out var days) && days != settings.LogRetentionDays)
        {
            settings.LogRetentionDays = days;
            changed = true;
        }

        if (changed) SettingsStore.Save();
        return changed;
    }

    private async void OnCleanLogsClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var days = SettingsStore.Current.LogRetentionDays;

        var choice = ChoiceWindow.Ask(owner, Loc.T("清理旧日志"),
            days > 0 ? Loc.F("清理超过 {0} 天的旧日志？", days) : Loc.T("清理全部旧日志？"),
            Loc.T("当前正在写入的日志文件会保留，只清理历史日志。"),
            new ChoiceOption(Loc.T("清理"), "clean", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "clean") return;

        var removed = await Task.Run(() => Log.Cleanup(days));
        var message = removed > 0
            ? Loc.F("已清理 {0} 份旧日志。", removed)
            : Loc.T("没有需要清理的旧日志。");

        ShowNotice(message, false);
        Notify(message, Loc.T("清理旧日志"), MessageBoxImage.Information);
    }

    private async void OnCleanTempClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);

        var choice = ChoiceWindow.Ask(owner, Loc.T("清理临时文件与缓存"),
            Loc.T("清理启动器临时目录与缓存目录里的残留文件？"),
            Loc.T("只清理启动器自己的 Temp 与 Cache 目录，不会动设置、存档、备份或游戏文件。"),
            new ChoiceOption(Loc.T("清理"), "clean", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "clean") return;

        var progress = ProgressWindow.Open(owner, Loc.T("清理临时文件与缓存"), Loc.T("正在清理…"),
            indeterminate: true, canCancel: false);

        int files = 0;
        long bytes = 0;

        try
        {
            var result = await Task.Run(() =>
            {
                var count = CleanDirectory(Paths.Temp, out var size);
                count += CleanDirectory(Paths.Cache, out var cacheSize);
                return (count, size + cacheSize);
            });

            files = result.Item1;
            bytes = result.Item2;
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Warn(Loc.F("清理临时文件失败：{0}", ex.Message));
            Notify(Loc.F("清理失败：{0}", ex.Message), Loc.T("清理临时文件与缓存"), MessageBoxImage.Warning);
            return;
        }

        progress.Finish();

        var message = Loc.F("已清理 {0} 个临时文件，释放 {1}。", files, BackupService.FormatSize(bytes));
        ShowNotice(message, false);
        Notify(message, Loc.T("清理临时文件与缓存"), MessageBoxImage.Information);
    }

    private static int CleanDirectory(string directory, out long bytes)
    {
        bytes = 0;
        var count = 0;

        try
        {
            if (!Directory.Exists(directory)) return 0;

            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var size = new FileInfo(file).Length;
                    File.Delete(file);
                    count++;
                    bytes += size;
                }
                catch
                {
                    // 正在被占用的文件跳过
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                try { Directory.Delete(sub, recursive: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("清理目录失败：{0}（{1}）", directory, ex.Message));
        }

        return count;
    }

    private async void OnCleanObjectsClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);

        var choice = ChoiceWindow.Ask(owner, Loc.T("清理无用对象库"),
            Loc.T("清理隔离实例对象库里已经不再被任何包层引用的文件？"),
            Loc.T("被当前包层引用的文件会保留；清理后下次启用包时可能需要重新读取包源文件。"),
            new ChoiceOption(Loc.T("清理"), "clean", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "clean") return;

        var progress = ProgressWindow.Open(owner, Loc.T("清理无用对象库"), Loc.T("正在检查各实例对象库…"),
            indeterminate: true, canCancel: false);

        int count = 0;
        long bytes = 0;

        try
        {
            var result = await Task.Run(() =>
            {
                var totalCount = 0;
                long totalBytes = 0;

                foreach (var instance in InstanceManager.All)
                {
                    if (!instance.IsolationEnabled) continue;
                    var (removed, freed) = PackageLayerService.CleanupOrphanObjects(instance);
                    totalCount += removed;
                    totalBytes += freed;
                }

                return (totalCount, totalBytes);
            });

            count = result.Item1;
            bytes = result.Item2;
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Warn(Loc.F("清理对象库失败：{0}", ex.Message));
            Notify(Loc.F("清理失败：{0}", ex.Message), Loc.T("清理无用对象库"), MessageBoxImage.Warning);
            return;
        }

        progress.Finish();

        var message = count > 0
            ? Loc.F("已清理 {0} 个无用对象文件，释放 {1}。", count, BackupService.FormatSize(bytes))
            : Loc.T("没有发现无用的对象库文件。");

        ShowNotice(message, false);
        Notify(message, Loc.T("清理无用对象库"), MessageBoxImage.Information);
    }

    private void OnCleanStaleUpdateClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);

        var choice = ChoiceWindow.Ask(owner, Loc.T("清理旧更新残留"),
            Loc.T("清理启动器更新留下的临时文件与多余旧版本备份？"),
            Loc.T("会保留最近一份旧版本备份，供「回滚到上一版本」使用。"),
            new ChoiceOption(Loc.T("清理"), "clean"),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "clean") return;

        LauncherUpdater.CleanupStaleFiles();
        RefreshAdvanced();
        Notify(Loc.T("已清理旧更新残留（保留最近一份回滚备份）。"), Loc.T("清理旧更新残留"),
            MessageBoxImage.Information);
    }

    private async void OnAdvancedExportDiagnosticClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("导出诊断包"),
            FileName = DiagnosticBundle.SuggestedFileName,
            Filter = Loc.T("压缩包 (*.zip)|*.zip")
        };

        if (dialog.ShowDialog(owner) != true) return;

        try
        {
            var (ok, message) = await Task.Run(() => DiagnosticBundle.Export(dialog.FileName));
            ShowNotice(message, !ok);
            if (!ok) Notify(message, Loc.T("导出诊断包"), MessageBoxImage.Warning);
            else Notify(message, Loc.T("导出诊断包"), MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("导出诊断包失败"), ex);
            Notify(Loc.F("导出诊断包失败：{0}", ex.Message), Loc.T("导出诊断包"), MessageBoxImage.Warning);
        }
    }

    private void OnRollbackLauncherClick(object sender, RoutedEventArgs e)
    {
        if (!LauncherUpdater.HasRollbackBackup)
        {
            Notify(Loc.T("还没有可回滚的上一版本备份。"), Loc.T("回滚启动器"), MessageBoxImage.Information);
            return;
        }

        var owner = Window.GetWindow(this);
        var answer = ChoiceWindow.Ask(owner, Loc.T("回滚到上一版本"),
            Loc.F("回滚到上一版本备份？\n{0}", LauncherUpdater.RollbackBackupPath ?? string.Empty),
            Loc.T("启动器会退出，由替换脚本把当前程序换成上一版本并重新启动。设置、存档、备份与包库都不会丢失。"),
            new ChoiceOption(Loc.T("回滚并重启"), "rollback", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (answer != "rollback") return;

        var (ok, message) = LauncherUpdater.TryStartRollback();

        if (!ok)
        {
            Notify(message, Loc.T("回滚启动器"), MessageBoxImage.Warning);
            return;
        }

        Notify(message, Loc.T("回滚启动器"), MessageBoxImage.Information);
        Application.Current?.Shutdown();
    }

    private void Notify(string message, string title, MessageBoxImage icon)
    {
        ShowBarNotice(message, icon == MessageBoxImage.Warning || icon == MessageBoxImage.Error);
    }

    private void ShowBarNotice(string text, bool isError)
    {
        if (BarNotice is null) return;

        LabNotice.Text = text;
        BarNotice.Visibility = Visibility.Visible;
        BarNotice.SetResourceReference(BackgroundProperty, isError ? "Status.DangerSoft" : "Accent.Faint");
    }

    private void OnDismissNoticeClick(object sender, RoutedEventArgs e)
        => BarNotice.Visibility = Visibility.Collapsed;

    // ————— 设置搜索 —————

    private static readonly (int Index, string Title, string Keywords)[] SettingsSearchIndex =
    [
        (0, "外观", "主题 明暗 深色 浅色 跟随系统 强调色 颜色 字体 圆角 动效 速度 透明度 缩放 快捷主题 外观方案 自动切换 定时 背景色"),
        (1, "主页设置", "主页 显示模式 简洁 默认 新闻 广告 节日 特效 问候 昵称 便签 时钟 音乐 小组件 待办 倒计时 系统状态 游戏数据 附加小组件"),
        (2, "主页背景", "背景 壁纸 轮播 模糊 暗化 视差 图片 视频 动图 填充 每页独立"),
        (3, "背景音乐", "音乐 歌曲 歌 播放 音量 循环 随机 曲目"),
        (4, "界面布局", "布局 拖动 缩放 隐藏 导航 编辑器 恢复默认 方案"),
        (5, "常用网站", "网站 链接 网址 常用网站"),
        (6, "天气城市", "天气 城市 温度"),
        (7, "扩展模块", "扩展 插件 清单 小组件 JSON"),
        (8, "程序更新", "更新 线路 GitHub Gitee 自动检查 下载 多线程"),
        (9, "联机设置", "联机 昵称 HUD 浮窗 透明度 联机昵称"),
        (10, "窗口与音效", "窗口 标题 图标 音效 关闭 行为 最小化 托盘 启动后 恢复窗口 记住位置"),
        (11, "开机自启", "自启 开机 启动"),
        (12, "游戏路径", "游戏路径 扫描 目录 同文件夹多实例 向导"),
        (13, "关于与存储", "关于 版本 数据目录 配置备份 恢复 存储"),
        (14, "语言", "语言 English 中文 简体 跟随系统"),
        (15, "高级", "高级 快捷键 热键 日志 清理 存档备份 诊断 回滚 通知 全局"),
        (16, "性能", "性能 模式 帧率 fps 回收 内存 日志级别 动效 离屏")
    ];

    private void OnSettingsSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (PanSettingsSearchResults is null) return;

        var query = TxtSettingsSearch.Text.Trim();

        if (query.Length == 0)
        {
            PanSettingsSearchResults.ItemsSource = null;
            PanSettingsSearchResults.Visibility = Visibility.Collapsed;
            return;
        }

        var results = SettingsSearchIndex
            .Where(item => Loc.T(item.Title).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                           item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                           item.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(item => new SettingsSearchResult
            {
                Index = item.Index,
                Display = Loc.T(item.Title)
            })
            .ToList();

        PanSettingsSearchResults.ItemsSource = results;
        PanSettingsSearchResults.Visibility = results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSettingsSearchResultClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SettingsSearchResult result }) return;

        TxtSettingsSearch.Text = string.Empty;
        PanSettingsSearchResults.Visibility = Visibility.Collapsed;
        (Window.GetWindow(this) as MainWindow)?.SelectSetupCategory(result.Index);
    }

    // ————— 扫描本机游戏目录 —————

    private async void OnScanGamesClick(object sender, RoutedEventArgs e)
    {
        if (BtnScanGames is null || !BtnScanGames.IsEnabled) return;

        BtnScanGames.IsEnabled = false;
        LabScanStatus.Text = Loc.T("正在扫描本机磁盘…");
        PanScanResults.ItemsSource = null;

        IReadOnlyList<GameInstallCandidate> found;

        try
        {
            found = await Task.Run(() => GameInstallScanner.Scan());
        }
        catch (Exception ex)
        {
            BtnScanGames.IsEnabled = true;
            LabScanStatus.Text = Loc.F("扫描失败：{0}", ex.Message);
            return;
        }

        BtnScanGames.IsEnabled = true;

        var rows = found.Select(item => new GameScanRow { Candidate = item }).ToList();
        PanScanResults.ItemsSource = rows;
        LabScanStatus.Text = rows.Count == 0
            ? Loc.T("未找到可用的游戏目录，可以手动在实例管理里添加。")
            : Loc.F("找到 {0} 个候选目录，点「创建实例」即可添加。", rows.Count);
    }

    private void OnCreateFromScanClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameScanRow row }) return;

        var owner = Window.GetWindow(this);
        var candidate = row.Candidate;
        var folderName = Path.GetFileName(candidate.Directory.TrimEnd('\\', '/'));
        var baseName = string.IsNullOrWhiteSpace(folderName)
            ? GameKinds.DisplayName(candidate.Kind)
            : Loc.F("{0} {1}", GameKinds.DisplayName(candidate.Kind), folderName);

        var name = baseName;
        for (var i = 2; InstanceManager.All.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)); i++)
            name = $"{baseName} ({i})";

        var result = InstanceManager.Add(name, candidate.Directory, string.Empty, candidate.Kind);

        if (result.Success)
        {
            ChoiceWindow.Info(owner, Loc.T("创建实例"), Loc.F("已创建实例「{0}」。", name),
                Loc.T("可到「实例管理 → 实例列表」继续编辑或直接启动。"));
        }
        else
        {
            ChoiceWindow.Warn(owner, Loc.T("创建实例"), result.Message);
        }
    }

    // ————— 首次运行向导 —————

    /// <summary>
    /// 老用户的手动入口：无条件开窗，既不做首次运行判定、也不动那个标记。
    /// </summary>
    private void OnRunWizardClick(object sender, RoutedEventArgs e)
        => new ConfigWizardWindow { Owner = Window.GetWindow(this) }.ShowDialog();

    // ————— 主题与强调色 —————

    private void OnThemeModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!Enum.TryParse<ThemeMode>(tag, out var mode)) return;

        ThemeService.SetTheme(mode, ThemeService.Accent);
        SettingsStore.Save();
        RefreshSelection();
        ThemeScheduleService.Refresh();

        Log.Info(Loc.F("主题模式已切换为 {0}", tag));
    }

    /// <summary>预设色卡。顺序与 <see cref="AccentTheme"/> 一致，点一下就换。</summary>
    private readonly List<Border> _accentSwatches = [];

    /// <summary>把某一套预设画成色卡：渐变底 + 名称，选中时描一圈强调色。</summary>
    private void BuildAccentPresets()
    {
        if (PanAccentPresets is null) return;

        PanAccentPresets.Children.Clear();
        _accentSwatches.Clear();

        foreach (var accent in Enum.GetValues<AccentTheme>())
        {
            var palette = ThemeService.PaletteOf(accent);
            var name = AccentName(accent);

            var gradient = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            gradient.GradientStops.Add(new GradientStop(palette.Deep, 0));
            gradient.GradientStops.Add(new GradientStop(palette.Base, 0.55));
            gradient.GradientStops.Add(new GradientStop(palette.Bright, 1));
            gradient.Freeze();

            // 名称压在渐变上：垫一层半透明黑，浅色色卡上也看得清
            var caption = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Padding = new Thickness(8, 3, 8, 3),
                CornerRadius = new CornerRadius(0, 0, 8, 8),
                Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0)),
                Child = new TextBlock
                {
                    Text = name,
                    FontSize = 11.5,
                    Foreground = Brushes.White,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };

            var swatch = new Border
            {
                Width = 92,
                Height = 58,
                Margin = new Thickness(0, 0, 8, 8),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Background = gradient,
                Cursor = Cursors.Hand,
                Tag = accent,
                ToolTip = name,
                Child = caption
            };

            swatch.MouseLeftButtonUp += OnAccentSwatchClick;

            _accentSwatches.Add(swatch);
            PanAccentPresets.Children.Add(swatch);
        }
    }

    private static string AccentName(AccentTheme accent) => accent switch
    {
        AccentTheme.Blue => Loc.T("湖蓝"),
        AccentTheme.Green => Loc.T("青绿"),
        AccentTheme.Purple => Loc.T("紫罗兰"),
        AccentTheme.Nord => Loc.T("北境"),
        AccentTheme.Catppuccin => Loc.T("雾紫"),
        AccentTheme.TokyoNight => Loc.T("夜东京"),
        AccentTheme.Dracula => Loc.T("德古拉"),
        AccentTheme.Gruvbox => Loc.T("暖橙"),
        AccentTheme.RosePine => Loc.T("玫瑰松"),
        AccentTheme.Solarized => Loc.T("日晒"),
        AccentTheme.Sakura => Loc.T("樱霞"),
        AccentTheme.Mint => Loc.T("薄荷"),
        AccentTheme.Amber => Loc.T("琥珀"),
        AccentTheme.Wine => Loc.T("酒红"),
        _ => Loc.T("默认")
    };

    /// <summary>一键应用预设主题：明暗模式 + 强调色 + 圆角倍率。</summary>
    private void OnThemePresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;

        var (mode, accent, corner) = tag switch
        {
            "classic-dark" => (ThemeMode.Dark, AccentTheme.Default, 1.0),
            "fresh-light" => (ThemeMode.Light, AccentTheme.Blue, 1.0),
            "sakura-light" => (ThemeMode.Light, AccentTheme.Sakura, 1.15),
            "geek-dark" => (ThemeMode.Dark, AccentTheme.TokyoNight, 0.85),
            "amber-light" => (ThemeMode.Light, AccentTheme.Amber, 1.05),
            "wine-dark" => (ThemeMode.Dark, AccentTheme.Wine, 1.0),
            _ => (ThemeMode.System, AccentTheme.Default, 1.0)
        };

        ThemeService.SetTheme(mode, accent);
        ThemeService.SetPresetAccent(accent);
        SettingsStore.Current.CornerRadiusScale = corner;
        SettingsStore.Save();

        AppearanceService.Apply();
        RefreshSelection();
        RefreshAppearance();
        ThemeScheduleService.Refresh();

        Log.Info(Loc.F("已应用快捷主题 {0}（{1} / {2}）", tag, mode, accent));
    }

    // ————— 外观方案与定时明暗 —————

    private List<AppearanceSchemeOption> _appearanceSchemeOptions = [];

    private void RefreshAppearanceSchemes()
    {
        if (CmbAppearanceScheme is null) return;

        var previousId = (CmbAppearanceScheme.SelectedItem as AppearanceSchemeOption)?.Scheme.Id;
        var options = AppearanceSchemeStore.All()
            .Select(scheme => new AppearanceSchemeOption { Scheme = scheme })
            .ToList();

        _appearanceSchemeOptions = options;
        CmbAppearanceScheme.ItemsSource = options;
        CmbAppearanceScheme.SelectedItem =
            options.FirstOrDefault(option => string.Equals(option.Scheme.Id, previousId, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault();
    }

    private AppearanceScheme? SelectedAppearanceScheme
        => (CmbAppearanceScheme?.SelectedItem as AppearanceSchemeOption)?.Scheme;

    private static string? ValidateAppearanceSchemeName(string value)
    {
        var name = (value ?? string.Empty).Trim();

        if (name.Length == 0) return Loc.T("请填写方案名称。");
        if (name.Length > 40) return Loc.T("方案名称不能超过 40 个字符。");

        if (AppearanceSchemeStore.All().Any(scheme => string.Equals(scheme.Name, name, StringComparison.OrdinalIgnoreCase)))
            return Loc.T("已有同名方案，请换一个名称。");

        return null;
    }

    /// <summary>套用外观方案：设置字段 → 主题与字体圆角 → 窗口透明度缩放 → 刷新控件。</summary>
    private void ApplyAppearanceScheme(AppearanceScheme scheme)
    {
        AppearanceSchemeStore.ApplyToSettings(scheme);

        var hasCustomAccent = !string.IsNullOrWhiteSpace(scheme.CustomAccentColor) &&
                              ThemeService.TryParseColor(scheme.CustomAccentColor, out _);
        if (!hasCustomAccent) SettingsStore.Current.CustomAccentColor = string.Empty;

        ThemeService.SetTheme(scheme.ThemeMode, scheme.Accent);
        AppearanceService.Apply();
        ThemeService.ApplySurfaceOpacity();
        SettingsStore.Save();

        ThemeScheduleService.Refresh();
        ApplyAppearanceToWindow();
        RefreshSelection();
        RefreshAppearance();
        RefreshAccentPicker();
        RefreshAutoThemeSchedule();

        Log.Info(Loc.F("已套用外观方案「{0}」", scheme.Name));
    }

    private void OnApplyAppearanceSchemeClick(object sender, RoutedEventArgs e)
    {
        var scheme = SelectedAppearanceScheme;
        if (scheme is null) return;

        ApplyAppearanceScheme(scheme);
        ChoiceWindow.Info(Window.GetWindow(this), Loc.T("外观方案"), Loc.F("已套用外观方案「{0}」。", scheme.Name));
    }

    private void OnSaveAppearanceSchemeClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var name = TextInputWindow.Ask(owner, Loc.T("保存外观方案"),
            Loc.T("为当前外观设置起一个方案名称："), string.Empty,
            Loc.T("方案名称不能为空，也不能与现有方案重名。"), ValidateAppearanceSchemeName);

        if (name is null) return;

        var result = AppearanceSchemeStore.CaptureCurrent(name);

        if (!result.Success)
        {
            ChoiceWindow.Warn(owner, Loc.T("保存外观方案"), result.Message);
            return;
        }

        RefreshAppearanceSchemes();
        if (result.Scheme is not null)
        {
            var options = CmbAppearanceScheme.ItemsSource as IEnumerable<AppearanceSchemeOption>;
            CmbAppearanceScheme.SelectedItem = options?.FirstOrDefault(option =>
                string.Equals(option.Scheme.Id, result.Scheme.Id, StringComparison.OrdinalIgnoreCase));
        }

        ChoiceWindow.Info(owner, Loc.T("保存外观方案"), result.Message);
    }

    private void OnExportAppearanceSchemeClick(object sender, RoutedEventArgs e)
    {
        var scheme = SelectedAppearanceScheme;
        if (scheme is null) return;

        var owner = Window.GetWindow(this);
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("导出外观方案"),
            FileName = $"{PathGuard.SanitizeFileName(scheme.Name)}_appearance.json",
            DefaultExt = ".json",
            Filter = Loc.T("方案文件 (*.json)|*.json")
        };

        if (dialog.ShowDialog(owner) != true) return;

        var (ok, message) = AppearanceSchemeStore.Export(scheme, dialog.FileName);
        if (ok) ChoiceWindow.Info(owner, Loc.T("导出外观方案"), message);
        else ChoiceWindow.Warn(owner, Loc.T("导出外观方案"), message);
    }

    private void OnImportAppearanceSchemeClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("导入外观方案"),
            Filter = Loc.T("方案文件 (*.json)|*.json|所有文件 (*.*)|*.*"),
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(owner) != true) return;

        var result = AppearanceSchemeStore.Import(dialog.FileName);

        if (!result.Success)
        {
            ChoiceWindow.Warn(owner, Loc.T("导入外观方案"), result.Message);
            return;
        }

        RefreshAppearanceSchemes();
        if (result.Scheme is not null && CmbAppearanceScheme?.ItemsSource is IEnumerable<AppearanceSchemeOption> options)
        {
            CmbAppearanceScheme.SelectedItem = options.FirstOrDefault(option =>
                string.Equals(option.Scheme.Id, result.Scheme.Id, StringComparison.OrdinalIgnoreCase));
        }

        ChoiceWindow.Info(owner, Loc.T("导入外观方案"), result.Message);
    }

    private void OnDeleteAppearanceSchemeClick(object sender, RoutedEventArgs e)
    {
        var scheme = SelectedAppearanceScheme;
        if (scheme is null) return;

        var owner = Window.GetWindow(this);
        if (scheme.BuiltIn)
        {
            ChoiceWindow.Warn(owner, Loc.T("删除外观方案"), Loc.T("内置方案不能删除。"));
            return;
        }

        var confirm = ChoiceWindow.Ask(owner, Loc.T("删除外观方案"),
            Loc.F("删除自定义外观方案「{0}」？", scheme.Name),
            Loc.T("只删除方案本身，不会改变当前正在使用的外观设置。"),
            new ChoiceOption(Loc.T("删除"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (confirm != "delete") return;

        var (ok, message) = AppearanceSchemeStore.Delete(scheme.Id);
        if (!ok)
        {
            ChoiceWindow.Warn(owner, Loc.T("删除外观方案"), message);
            return;
        }

        RefreshAppearanceSchemes();
    }

    // ————— 按时间自动切换明暗 —————

    private void RefreshAutoThemeSchedule()
    {
        if (BtnAutoThemeSchedule is null) return;

        var settings = SettingsStore.Current;

        BtnAutoThemeSchedule.Content = settings.AutoThemeScheduleEnabled
            ? Loc.T("自动切换：已开启")
            : Loc.T("自动切换：已关闭");
        BtnAutoThemeSchedule.Tone = settings.AutoThemeScheduleEnabled ? ButtonTone.Solid : ButtonTone.Outline;

        TxtAutoThemeDayStart.Text = ThemeSchedule.NormalizeTime(settings.AutoThemeDayStart, ThemeSchedule.DefaultDayStart);
        TxtAutoThemeNightStart.Text = ThemeSchedule.NormalizeTime(settings.AutoThemeNightStart, ThemeSchedule.DefaultNightStart);
    }

    private void OnAutoThemeScheduleClick(object sender, RoutedEventArgs e)
    {
        var settings = SettingsStore.Current;
        settings.AutoThemeScheduleEnabled = !settings.AutoThemeScheduleEnabled;
        SettingsStore.Save();

        RefreshAutoThemeSchedule();
        ThemeScheduleService.Refresh();

        Log.Info(settings.AutoThemeScheduleEnabled ? Loc.T("已开启按时间自动切换明暗主题") : Loc.T("已关闭按时间自动切换明暗主题"));
    }

    private void OnAutoThemeTimeLostFocus(object sender, RoutedEventArgs e) => CommitAutoThemeTimes();

    /// <summary>落盘自动明暗的两个时间输入框；非法输入会退回当前生效值。</summary>
    private void CommitAutoThemeTimes()
    {
        if (TxtAutoThemeDayStart is null || TxtAutoThemeNightStart is null) return;

        var settings = SettingsStore.Current;
        var day = ThemeSchedule.NormalizeTime(TxtAutoThemeDayStart.Text, settings.AutoThemeDayStart);
        var night = ThemeSchedule.NormalizeTime(TxtAutoThemeNightStart.Text, settings.AutoThemeNightStart);

        if (!string.Equals(day, settings.AutoThemeDayStart, StringComparison.Ordinal) ||
            !string.Equals(night, settings.AutoThemeNightStart, StringComparison.Ordinal))
        {
            settings.AutoThemeDayStart = day;
            settings.AutoThemeNightStart = night;
            SettingsStore.Save();
            ThemeScheduleService.Refresh();
        }

        if (TxtAutoThemeDayStart.Text != day) TxtAutoThemeDayStart.Text = day;
        if (TxtAutoThemeNightStart.Text != night) TxtAutoThemeNightStart.Text = night;
    }

    private void OnAccentSwatchClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AccentTheme accent }) return;

        ThemeService.SetPresetAccent(accent);
        SettingsStore.Save();
        RefreshSelection();

        Log.Info(Loc.F("强调色已切换为预设 {0}", accent));
    }

    // ————— 自定义强调色取色器 —————

    /// <summary>把当前生效的强调色同步到取色器（滑块 / hex / 预览），并刷新按钮状态。</summary>
    private void RefreshAccentPicker()
    {
        if (BtnAccentApply is null) return;

        var color = ThemeService.CurrentAccentColor;
        var (hue, saturation, lightness) = ThemeService.ToHsl(color);

        _suppressAccentPicker = true;
        SldAccentHue.Value = Math.Round(hue);
        SldAccentSat.Value = Math.Round(saturation * 100);
        SldAccentLight.Value = Math.Round(lightness * 100);
        _suppressAccentPicker = false;

        UpdateAccentPreview(color);

        BtnAccentClear.IsEnabled = ThemeService.HasCustomAccent;
        SetAccentHint(ThemeService.HasCustomAccent
            ? Loc.T("当前使用自定义强调色；点「用预设色」可回到上面的预设。")
            : Loc.T("拖动滑块或直接填 #RRGGBB 后点「应用」；也可以从当前主页背景里取主色。"), warn: false);
    }

    /// <summary>滑块 / hex / 预览三者同步，不落盘、不换主题。</summary>
    private void UpdateAccentPreview(Color color)
    {
        // 构造期滑块被夹值会触发 ValueChanged，那时后面的标签还没建好
        if (BorAccentPreview is null || LabAccentHue is null) return;

        var brush = new SolidColorBrush(color);
        brush.Freeze();

        BorAccentPreview.Background = brush;

        // 用户正在输入 hex 时别把他打的字覆盖掉
        if (!TxtAccentHex.IsKeyboardFocusWithin) TxtAccentHex.Text = ThemeService.ToHex(color);

        LabAccentHue.Text = $"{SldAccentHue.Value:0}°";
        LabAccentSat.Text = $"{SldAccentSat.Value:0}%";
        LabAccentLight.Text = $"{SldAccentLight.Value:0}%";
    }

    private Color PickerColor()
        => ThemeService.FromHsl(SldAccentHue.Value, SldAccentSat.Value / 100d, SldAccentLight.Value / 100d);

    private void OnAccentPickerChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressAccentPicker || BorAccentPreview is null) return;
        UpdateAccentPreview(PickerColor());
    }

    private void OnApplyCustomAccentClick(object sender, RoutedEventArgs e)
    {
        // hex 里填了有效颜色就用它，否则用当前滑块的颜色
        var text = TxtAccentHex.Text?.Trim();
        var hex = ThemeService.TryParseColor(text, out var parsed)
            ? ThemeService.ToHex(parsed)
            : ThemeService.ToHex(PickerColor());

        if (!ThemeService.SetCustomAccent(hex))
        {
            SetAccentHint(Loc.T("颜色格式不对，请用 #RRGGBB。"), warn: true);
            return;
        }

        SettingsStore.Save();
        RefreshSelection();

        Log.Info(Loc.F("强调色已设为自定义 {0}", ThemeService.ToHex(ThemeService.CurrentAccentColor)));
    }

    private void OnAccentHexKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;

        OnApplyCustomAccentClick(sender, e);
        e.Handled = true;
    }

    private void OnAccentFromBackgroundClick(object sender, RoutedEventArgs e)
    {
        var path = BackgroundService.ResolveExistingFile(SettingsStore.Current.Background.FileName);

        if (path is null)
        {
            SetAccentHint(Loc.T("还没有可用的主页背景，先去「主页背景」选一张图片。"), warn: true);
            return;
        }

        var color = AccentExtractor.FromImage(path);

        if (color is null)
        {
            SetAccentHint(Loc.T("这张背景取不出可用的颜色，换一张试试（纯灰或过暗的图信息量太少）。"), warn: true);
            return;
        }

        ThemeService.SetCustomAccent(ThemeService.ToHex(color.Value));
        SettingsStore.Save();
        RefreshSelection();

        var applied = ThemeService.ToHex(ThemeService.CurrentAccentColor);
        SetAccentHint(Loc.F("已从背景图取色：{0}", applied), warn: false);
        Log.Info(Loc.F("强调色已从背景图取色：{0}", applied));
    }

    private void OnClearCustomAccentClick(object sender, RoutedEventArgs e)
    {
        if (!ThemeService.HasCustomAccent) return;

        ThemeService.ClearCustomAccent();
        SettingsStore.Save();
        RefreshSelection();

        SetAccentHint(Loc.T("已回到预设强调色。"), warn: false);
    }

    private void SetAccentHint(string message, bool warn)
    {
        if (LabAccentHint is null) return;

        LabAccentHint.Text = message;
        LabAccentHint.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    private void RefreshSelection()
    {
        BtnThemeLight.Tone = ThemeService.Mode == ThemeMode.Light ? ButtonTone.Solid : ButtonTone.Outline;
        BtnThemeDark.Tone = ThemeService.Mode == ThemeMode.Dark ? ButtonTone.Solid : ButtonTone.Outline;
        BtnThemeSystem.Tone = ThemeService.Mode == ThemeMode.System ? ButtonTone.Solid : ButtonTone.Outline;

        foreach (var swatch in _accentSwatches)
        {
            var active = !ThemeService.HasCustomAccent && swatch.Tag is AccentTheme theme && ThemeService.Accent == theme;

            // 选中描边用文字主色而不是强调色：强调色与色卡自身的渐变太接近，描上去会看不出来
            swatch.BorderBrush = active ? ThemeColors.Brush(this, "Text.Primary") : Brushes.Transparent;
        }

        RefreshAccentPicker();
    }

    // ————— 窗口透明度 / 界面缩放 —————

    private void OnWindowOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_appearanceReady || _suppressAppearanceChanged) return;

        var value = Math.Round(e.NewValue, 2);
        if (Math.Abs(value - SettingsStore.Current.WindowOpacity) < 0.001) return;

        SettingsStore.Current.WindowOpacity = value;
        SettingsStore.Save();

        RefreshAppearanceLabels();
        ApplyAppearanceToWindow();
    }

    private void OnUiScaleChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_appearanceReady || _suppressAppearanceChanged) return;

        var value = Math.Round(e.NewValue, 2);
        if (Math.Abs(value - SettingsStore.Current.UiScale) < 0.001) return;

        SettingsStore.Current.UiScale = value;
        SettingsStore.Save();

        RefreshAppearanceLabels();
        ApplyAppearanceToWindow();
    }

    /// <summary>
    /// 卡片 / 组件透明度：只重算承载面画刷，不走整窗口的 <see cref="ApplyAppearanceToWindow"/>，
    /// 也不触发 <c>ThemeChanged</c>，省得主页背景跟着白重铺一遍。
    /// </summary>
    private void OnSurfaceOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_appearanceReady || _suppressAppearanceChanged) return;

        var value = Math.Round(e.NewValue, 2);
        if (Math.Abs(value - SettingsStore.Current.SurfaceOpacity) < 0.001) return;

        SettingsStore.Current.SurfaceOpacity = value;
        SettingsStore.Save();

        RefreshAppearanceLabels();
        ThemeService.ApplySurfaceOpacity();
    }

    private void RefreshAppearance()
    {
        if (SldOpacity is null || SldScale is null || SldSurfaceOpacity is null) return;

        _suppressAppearanceChanged = true;
        SldOpacity.Value = Math.Clamp(SettingsStore.Current.WindowOpacity, Settings.MinWindowOpacity, Settings.MaxWindowOpacity);
        SldScale.Value = Math.Clamp(SettingsStore.Current.UiScale, Settings.MinUiScale, Settings.MaxUiScale);
        SldSurfaceOpacity.Value = Math.Clamp(SettingsStore.Current.SurfaceOpacity, Settings.MinSurfaceOpacity, Settings.MaxSurfaceOpacity);

        if (SldCornerRadius is not null) SldCornerRadius.Value = SettingsStore.Current.CornerRadiusScale;
        if (SldAnimSpeed is not null) SldAnimSpeed.Value = SettingsStore.Current.AnimationSpeed;

        _suppressAppearanceChanged = false;

        RefreshAppearanceLabels();
    }

    private void RefreshAppearanceLabels()
    {
        if (LabOpacity is not null) LabOpacity.Text = $"{SettingsStore.Current.WindowOpacity * 100:0}%";
        if (LabScale is not null) LabScale.Text = $"{SettingsStore.Current.UiScale:0.00}×";
        if (LabSurfaceOpacity is not null) LabSurfaceOpacity.Text = $"{SettingsStore.Current.SurfaceOpacity * 100:0}%";

        if (LabCornerRadius is not null) LabCornerRadius.Text = $"{SettingsStore.Current.CornerRadiusScale:0.00}×";

        var animations = SettingsStore.Current.AnimationsEnabled;

        if (LabAnimSpeed is not null) LabAnimSpeed.Text = $"{SettingsStore.Current.AnimationSpeed:0.0}×";
        if (SldAnimSpeed is not null) SldAnimSpeed.IsEnabled = animations;

        if (BtnAnimations is not null)
        {
            BtnAnimations.Content = animations ? Loc.T("已开启") : Loc.T("已关闭");
            BtnAnimations.Tone = animations ? ButtonTone.Solid : ButtonTone.Outline;
        }
    }

    /// <summary>让主窗口按最新设置重设透明度与缩放。</summary>
    private void ApplyAppearanceToWindow()
        => (Window.GetWindow(this) as MainWindow)?.ApplyAppearance();

    // ————— 界面字体 / 圆角 / 动效 —————

    /// <summary>字体下拉框里代表「内置默认字体」的那一项（属性：随界面语言变化）。</summary>
    private static string DefaultFontLabel => Loc.T("（默认）系统界面字体");

    /// <summary>把系统已安装字体的名字填进下拉框；首项是内置默认。构造时调一次。</summary>
    /// <summary>系统字体列表缓存：枚举一次要读整套字体注册信息，只在首次打开设置页时在空闲阶段取一次。</summary>
    private static IReadOnlyList<string>? _systemFontNamesCache;

    private void BuildFontList()
    {
        if (CmbAppFont is null) return;

        if (_systemFontNamesCache is not null)
        {
            ApplyFontList();
            return;
        }

        // 首次进入设置页：先只放默认项，等页面渲染和入场动画走完、空闲时再枚举系统字体
        _suppressFontChanged = true;
        CmbAppFont.ItemsSource = new[] { DefaultFontLabel };
        CmbAppFont.SelectedItem = DefaultFontLabel;
        _suppressFontChanged = false;

        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (CmbAppFont is null) return;

            var names = new List<string>();

            try
            {
                names.AddRange(Fonts.SystemFontFamilies
                    .Select(font => font.Source)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.CurrentCultureIgnoreCase)
                    .OrderBy(name => name, StringComparer.CurrentCulture));
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("枚举系统字体失败，只保留默认项：{0}", ex.Message));
            }

            _systemFontNamesCache = names;
            ApplyFontList();
        }));
    }

    private void ApplyFontList()
    {
        if (CmbAppFont is null) return;

        var names = new List<string> { DefaultFontLabel };
        if (_systemFontNamesCache is not null) names.AddRange(_systemFontNamesCache);

        _suppressFontChanged = true;

        CmbAppFont.ItemsSource = names;
        CmbAppFont.SelectedItem = ResolveFontSelection(SettingsStore.Current.AppFontFamily, names);

        _suppressFontChanged = false;

        UpdateFontPreview();
    }

    private static string ResolveFontSelection(string configured, IReadOnlyList<string> names)
    {
        if (string.IsNullOrWhiteSpace(configured)) return DefaultFontLabel;

        var match = names.FirstOrDefault(name => string.Equals(name, configured, StringComparison.CurrentCultureIgnoreCase));

        // 字体被卸载 / 名字对不上时落回默认项，不显示一个选不中的空白
        return match ?? DefaultFontLabel;
    }

    private void OnAppFontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFontChanged) return;
        if (CmbAppFont.SelectedItem is not string name) return;

        SettingsStore.Current.AppFontFamily = name == DefaultFontLabel ? string.Empty : name;
        SettingsStore.Save();

        AppearanceService.Apply();
        UpdateFontPreview();

        Log.Info(Loc.F("界面字体已切换为 {0}", (string.IsNullOrWhiteSpace(SettingsStore.Current.AppFontFamily) ? Loc.T("默认") : name)));
    }

    private void UpdateFontPreview()
    {
        if (LabFontPreview is null) return;

        var name = SettingsStore.Current.AppFontFamily;

        LabFontPreview.FontFamily = string.IsNullOrWhiteSpace(name)
            ? new FontFamily(AppearanceService.DefaultFont)
            : new FontFamily(name);
    }

    // ————— 界面语言 —————

    /// <summary>按 <see cref="Loc.Available"/> 填语言下拉框，选中当前语言。</summary>
    private void RefreshLanguage()
    {
        if (CmbLanguage is null) return;

        _suppressLanguageChanged = true;

        CmbLanguage.ItemsSource = Loc.Available;
        CmbLanguage.SelectedItem =
            Loc.Available.FirstOrDefault(option => option.Code.Equals(Loc.Current, StringComparison.OrdinalIgnoreCase))
            ?? Loc.Available.FirstOrDefault();

        _suppressLanguageChanged = false;
    }

    /// <summary>「跟随系统」开关的文案与选中态。</summary>
    private void RefreshAutoLanguage()
    {
        if (BtnAutoLanguage is null) return;

        var enabled = SettingsStore.Current.AutoLanguage;

        BtnAutoLanguage.Content = enabled ? Loc.T("已开启") : Loc.T("已关闭");
        BtnAutoLanguage.Tone = enabled ? ButtonTone.Solid : ButtonTone.Outline;
    }

    /// <summary>「同文件夹多实例」开关的文案与状态。</summary>
    private void RefreshAllowSharedGameDir()
    {
        if (BtnAllowSharedGameDir is null) return;

        var enabled = SettingsStore.Current.AllowSharedGameDir;

        BtnAllowSharedGameDir.Content = enabled ? Loc.T("已开启") : Loc.T("已关闭");
        BtnAllowSharedGameDir.Tone = enabled ? ButtonTone.Solid : ButtonTone.Outline;
    }

    /// <summary>「点右上角 × 时」下拉框：填入三个选项并选中当前值。</summary>
    private void RefreshCloseAction()
    {
        if (CmbCloseAction is null) return;

        _suppressCloseAction = true;

        CmbCloseAction.ItemsSource = new[]
        {
            new CloseActionOption(CloseAction.Ask, Loc.T("每次询问")),
            new CloseActionOption(CloseAction.MinimizeToTray, Loc.T("最小化到托盘")),
            new CloseActionOption(CloseAction.Exit, Loc.T("直接退出"))
        };

        CmbCloseAction.SelectedIndex = SettingsStore.Current.CloseAction switch
        {
            CloseAction.Exit => 2,
            CloseAction.MinimizeToTray => 1,
            _ => 0
        };

        _suppressCloseAction = false;
    }

    /// <summary>切换「点右上角 × 时」的行为并保存。</summary>
    private void OnCloseActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCloseAction) return;
        if (CmbCloseAction.SelectedItem is not CloseActionOption option) return;
        if (SettingsStore.Current.CloseAction == option.Action) return;

        SettingsStore.Current.CloseAction = option.Action;
        SettingsStore.Save();

        Log.Info(Loc.F("点右上角 × 时的行为已改为 {0}", option.DisplayName));
    }

    /// <summary>
    /// 「同文件夹多实例」开关：打开后同一个游戏目录可以再建实例（用于一个文件夹里的多个版本）。
    /// 只改开关本身，已有实例一概不动。
    /// </summary>
    private void OnToggleAllowSharedGameDirClick(object sender, RoutedEventArgs e)
    {
        var enabled = !SettingsStore.Current.AllowSharedGameDir;

        SettingsStore.Current.AllowSharedGameDir = enabled;
        SettingsStore.Save();

        RefreshAllowSharedGameDir();

        Log.Info(Loc.F("同文件夹多实例已{0}", enabled ? Loc.T("开启") : Loc.T("关闭")));
    }

    /// <summary>
    /// 切换界面语言：存设置后交给 <see cref="Loc.SetLanguage"/> 广播，
    /// 主窗口收到后重建页面与托盘菜单（本页也在其中，所以这里不用自己刷新界面）。
    /// </summary>
    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLanguageChanged) return;
        if (CmbLanguage.SelectedItem is not LanguageOption option) return;
        if (option.Code.Equals(Loc.Current, StringComparison.OrdinalIgnoreCase)) return;

        SettingsStore.Current.Language = option.Code;

        // 用户明确挑了一次语言，就算定下来了：关掉「跟随系统」，否则下次启动又会被系统判定覆盖掉
        SettingsStore.Current.AutoLanguage = false;

        SettingsStore.Save();
        RefreshAutoLanguage();

        Log.Info(Loc.F("界面语言已切换为 {0}（{1}）", option.DisplayName, option.Code));

        Loc.SetLanguage(option.Code);
    }

    /// <summary>
    /// 「跟随系统」开关：打开时当场按系统时区与区域判一次，让用户马上看到结果；
    /// 判不出来就保持当前语言不动（开关照样是开着的，下次启动再判）。
    /// </summary>
    private void OnToggleAutoLanguageClick(object sender, RoutedEventArgs e)
    {
        var enabled = !SettingsStore.Current.AutoLanguage;

        SettingsStore.Current.AutoLanguage = enabled;
        SettingsStore.Save();

        RefreshAutoLanguage();

        Log.Info(Loc.F("跟随系统语言已{0}", enabled ? Loc.T("开启") : Loc.T("关闭")));

        if (!enabled) return;

        var detected = Loc.DetectSystemLanguage();
        if (detected is null || detected.Equals(Loc.Current, StringComparison.OrdinalIgnoreCase)) return;

        SettingsStore.Current.Language = detected;
        SettingsStore.Save();

        Loc.SetLanguage(detected);
    }

    private void OnCornerRadiusChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_appearanceReady || _suppressAppearanceChanged) return;

        var value = Math.Round(e.NewValue, 2);
        if (Math.Abs(value - SettingsStore.Current.CornerRadiusScale) < 0.001) return;

        SettingsStore.Current.CornerRadiusScale = value;
        SettingsStore.Save();

        AppearanceService.Apply();
        RefreshAppearanceLabels();
    }

    private void OnAnimSpeedChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_appearanceReady || _suppressAppearanceChanged) return;

        var value = Math.Round(e.NewValue, 1);
        if (Math.Abs(value - SettingsStore.Current.AnimationSpeed) < 0.001) return;

        SettingsStore.Current.AnimationSpeed = value;
        SettingsStore.Save();
        RefreshAppearanceLabels();
    }

    private void OnToggleAnimationsClick(object sender, RoutedEventArgs e)
    {
        var enabled = !SettingsStore.Current.AnimationsEnabled;

        SettingsStore.Current.AnimationsEnabled = enabled;
        SettingsStore.Save();

        RefreshAppearanceLabels();

        Log.Info(Loc.F("界面动效已{0}", (enabled ? Loc.T("开启") : Loc.T("关闭"))));
    }

    // ————— 程序更新 —————

    /// <summary>刷新更新相关的控件：开关、线路选择、上次检查时间，以及按钮的三态文案。</summary>
    private void RefreshUpdate()
    {
        if (BtnAutoCheckUpdate is null || BtnCheckUpdate is null) return;

        var enabled = SettingsStore.Current.CheckUpdateOnStartup;

        BtnAutoCheckUpdate.Content = enabled ? Loc.T("已开启") : Loc.T("已关闭");
        BtnAutoCheckUpdate.Tone = enabled ? ButtonTone.Solid : ButtonTone.Outline;

        var source = SettingsStore.Current.LauncherUpdateSource;

        BtnUpdateSourceAuto.Tone = source == LauncherUpdateSource.Auto ? ButtonTone.Solid : ButtonTone.Outline;
        BtnUpdateSourceGitHub.Tone = source == LauncherUpdateSource.GitHub ? ButtonTone.Solid : ButtonTone.Outline;
        BtnUpdateSourceGitee.Tone = source == LauncherUpdateSource.Gitee ? ButtonTone.Solid : ButtonTone.Outline;

        var multiThread = SettingsStore.Current.MultiThreadDownload;

        BtnMultiThreadDownload.Content = multiThread ? Loc.T("已开启") : Loc.T("已关闭");
        BtnMultiThreadDownload.Tone = multiThread ? ButtonTone.Solid : ButtonTone.Outline;

        LabUpdateLastCheck.Text = SettingsStore.Current.LastUpdateCheck is { } checkedAt
            ? Loc.F("上次检查：{0:yyyy-MM-dd HH:mm}", checkedAt)
            : Loc.T("上次检查：还没有检查过");

        // 三态按钮：还没有结果时是「检查」；查到了但发布页没挂可自动更新的文件时只能去发布页
        BtnCheckUpdate.Content = _updateInfo switch
        {
            null => Loc.T("检查启动器更新"),
            { Asset: null } => Loc.T("打开下载页"),
            _ => Loc.F("下载并更新到 v{0}", _updateInfo.Version)
        };

        BtnCheckUpdate.Tone = ButtonTone.Solid;
    }

    private void OnAutoCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        var enabled = !SettingsStore.Current.CheckUpdateOnStartup;

        SettingsStore.Current.CheckUpdateOnStartup = enabled;
        SettingsStore.Save();

        RefreshUpdate();
        SetUpdateStatus(enabled
            ? Loc.T("已开启：下次启动会在后台检查一次新版本。")
            : Loc.T("已关闭：启动时不再提示普通更新（跨主/次版本的强制更新仍会检查），也可点下面的按钮手动检查。"), warn: false);

        Log.Info(Loc.F("启动时自动检查更新已{0}", (enabled ? Loc.T("开启") : Loc.T("关闭"))));
    }

    private void OnUpdateSourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!Enum.TryParse<LauncherUpdateSource>(tag, out var source)) return;

        SettingsStore.Current.LauncherUpdateSource = source;
        SettingsStore.Save();

        RefreshUpdate();
        SetUpdateStatus(Loc.F("更新线路已改为「{0}」。", tag), warn: false);

        Log.Info(Loc.F("更新线路已切换为 {0}", tag));
    }

    private void OnMultiThreadDownloadClick(object sender, RoutedEventArgs e)
    {
        var enabled = !SettingsStore.Current.MultiThreadDownload;

        SettingsStore.Current.MultiThreadDownload = enabled;
        SettingsStore.Save();

        RefreshUpdate();
        SetUpdateStatus(enabled
            ? Loc.T("已开启多线程下载：大文件会分片并发下载。")
            : Loc.T("已关闭多线程下载：改为单连接下载，适合并发连接被限速的网络。"), warn: false);

        Log.Info(Loc.F("多线程下载已{0}", (enabled ? Loc.T("开启") : Loc.T("关闭"))));
    }

    /// <summary>
    /// 三态按钮：第一次点是检查；查出新版本后变成「下载并更新到 vX.Y.Z」或「打开下载页」。
    /// 更新成功后本进程会自行退出，由替换脚本换掉 exe 再重新打开。
    /// </summary>
    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_checkingUpdate) return;

        var window = Window.GetWindow(this);
        if (window is null) return;

        if (_updateInfo is { } known)
        {
            await LauncherUpdateFlow.InstallAsync(window, known);
            return;
        }

        _checkingUpdate = true;
        BtnCheckUpdate.IsEnabled = false;
        SetUpdateStatus(Loc.T("正在检查新版本…"), warn: false);

        try
        {
            var result = await LauncherUpdateFlow.CheckAsync();

            if (result.Update is not null) _updateInfo = result.Update;

            SetUpdateStatus(result.Message, warn: result.Status == UpdateCheckStatus.Failed);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("检查启动器更新失败：{0}", ex.Message));
            SetUpdateStatus(Loc.F("检查更新失败：{0}", ex.Message), warn: true);
        }
        finally
        {
            _checkingUpdate = false;
            BtnCheckUpdate.IsEnabled = true;
            RefreshUpdate();
        }
    }

    private void SetUpdateStatus(string message, bool warn)
    {
        LabUpdateStatus.Text = message;
        LabUpdateStatus.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 联机设置：昵称 —————

    /// <summary>
    /// 联机昵称与 CnCNet 客户端的玩家名（Handle）共用同一个值：
    /// 游戏里有 Handle 就以它为准（顺手同步回 HMOL 设置），没有就沿用 HMOL 里存的名字。
    /// </summary>
    private void RefreshNickname()
    {
        if (TxtNickname is null) return;

        var gameDir = InstanceManager.Current?.EffectiveGameDir;
        var handle = CnCNetProfile.ReadHandle(gameDir);

        if (handle is not null && !string.Equals(handle, SettingsStore.Current.Nickname, StringComparison.Ordinal))
        {
            SettingsStore.Current.Nickname = handle;
            SettingsStore.Save();

            Log.Info(Loc.F("已按 CnCNet 玩家名同步联机昵称：{0}", handle));
        }

        // 有游戏目录时按客户端的 MaxNameLength 限制输入长度，避免两个名字被截成不一样
        TxtNickname.MaxLength = string.IsNullOrWhiteSpace(gameDir) ? 0 : CnCNetProfile.MaxNameLength(gameDir);

        _suppressNicknameChanged = true;
        TxtNickname.Text = SettingsStore.Current.Nickname;
        _suppressNicknameChanged = false;

        RefreshNicknameHint();
    }

    private void OnNicknameChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressNicknameChanged || LabNicknameHint is null) return;

        LabNicknameHint.Text = Loc.T("有未保存的改动，点「保存昵称」后生效（会同时写入 CnCNet 玩家名）。");
        LabNicknameHint.SetResourceReference(TextBlock.ForegroundProperty, "Text.Tertiary");
    }

    private void OnSaveNicknameClick(object sender, RoutedEventArgs e) => CommitNickname();

    /// <summary>
    /// 保存昵称：写回 HMOL 设置，并同步写入 CnCNet 客户端的 <c>[MultiPlayer] Handle</c>，
    /// 让启动器与 CnCNet 的玩家名始终一致。
    /// </summary>
    private void CommitNickname()
    {
        if (TxtNickname is null) return;

        var nickname = (TxtNickname.Text ?? string.Empty).Trim();

        if (!string.Equals(nickname, SettingsStore.Current.Nickname, StringComparison.Ordinal))
        {
            SettingsStore.Current.Nickname = nickname;
            SettingsStore.Save();

            Log.Info(Loc.T("已更新联机昵称设置"));
        }

        var gameDir = InstanceManager.Current?.EffectiveGameDir;

        if (string.IsNullOrWhiteSpace(gameDir) || nickname.Length == 0)
        {
            RefreshNicknameHint();
            return;
        }

        var error = CnCNetProfile.WriteHandle(gameDir, nickname);

        if (error is null)
        {
            Log.Info(Loc.F("CnCNet 玩家名已同步为：{0}", nickname));
            RefreshNicknameHint();
            return;
        }

        SetNicknameHint(Loc.F("CnCNet 玩家名没同步成功：{0}", error), warn: true);
    }

    private void RefreshNicknameHint()
    {
        if (LabNicknameHint is null) return;

        var nickname = SettingsStore.Current.Nickname;
        var gameDir = InstanceManager.Current?.EffectiveGameDir;
        var file = CnCNetProfile.SettingsFileOf(gameDir);

        var head = string.IsNullOrWhiteSpace(nickname)
            ? Loc.T("未设置昵称，联机时会使用默认名称。")
            : Loc.F("当前昵称：{0}", nickname);

        var sync = file is null
            ? Loc.T("没找到 CnCNet 设置文件（如 RA2MO.ini），保存后只改 HMOL 的昵称。")
            : Loc.F("与 CnCNet 玩家名共用同一个值：保存后会写入 {0} 的 [MultiPlayer] Handle（最长 {1} 个字符）。", Path.GetFileName(file), CnCNetProfile.MaxNameLength(gameDir!));

        SetNicknameHint($"{head}\n{sync}", warn: false);
    }

    private void SetNicknameHint(string message, bool warn)
    {
        LabNicknameHint.Text = message;
        LabNicknameHint.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 高级 · 联机反作弊校验（默认关闭） —————

    private bool _suppressAntiCheatChanged;

    /// <summary>刷新高级页的「联机反作弊校验」勾选框与说明。默认关闭；当前实例被锁定时勾选且不可改。</summary>
    private void RefreshMultiplayerAntiCheat()
    {
        if (ChkMultiplayerAntiCheat is null) return;

        var instance = InstanceManager.Current;
        var locked = instance?.IsAntiCheatLocked == true;
        var enabled = locked || SettingsStore.Current.MultiplayerAntiCheat;

        _suppressAntiCheatChanged = true;
        ChkMultiplayerAntiCheat.IsChecked = enabled;
        ChkMultiplayerAntiCheat.IsEnabled = !locked;
        _suppressAntiCheatChanged = false;

        if (locked)
        {
            SetMultiplayerAntiCheatHint(
                Loc.F("当前实例「{0}」由导出者锁定为强制开启反作弊，无法在这里关闭；启动该实例时一定会执行环境校验，并把结果写进带签名的会话信息。", instance!.Name),
                warn: false);
            return;
        }

        SetMultiplayerAntiCheatHint(enabled
            ? Loc.T("已开启：启动游戏前会只读扫描游戏目录可疑文件、修改器进程/窗口、调试驱动与已知监听端口，结果写入带签名的 HMOL 会话文件；联机补丁也开启反作弊时，任意一方检测到修改器特征都会拦截开局（不再允许强行开始）。只在本机读取，不上传。")
            : Loc.T("默认关闭。开启后启动器会在启动游戏前做一次只读环境检查，并把结果写进带签名的会话信息；联机补丁也开启反作弊时，检测到外挂会直接拦截开局。只在本机读取，不上传。"),
            warn: false);
    }

    private void OnAntiCheatCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressAntiCheatChanged) return;
        if (InstanceManager.Current?.IsAntiCheatLocked == true)
        {
            RefreshMultiplayerAntiCheat();
            return;
        }

        var enabled = ChkMultiplayerAntiCheat.IsChecked == true;
        if (enabled == SettingsStore.Current.MultiplayerAntiCheat)
        {
            RefreshMultiplayerAntiCheat();
            return;
        }

        SettingsStore.Current.MultiplayerAntiCheat = enabled;
        SettingsStore.Save();

        RefreshMultiplayerAntiCheat();
        Log.Info(Loc.F("联机反作弊校验已{0}", enabled ? Loc.T("开启") : Loc.T("关闭")));
    }

    /// <summary>实例列表 / 当前实例变化时同步反作弊开关的锁定状态。可能来自后台线程。</summary>
    private void OnStoreChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(RefreshMultiplayerAntiCheat);
            return;
        }

        RefreshMultiplayerAntiCheat();
    }

    private void SetMultiplayerAntiCheatHint(string message, bool warn)
    {
        LabMultiplayerAntiCheat.Text = message;
        LabMultiplayerAntiCheat.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 游戏内 HUD —————

    /// <summary>把联机配置里的 HUD 透明度刷到滑块上（构造、进入页面、切分类时调用）。</summary>
    private void RefreshHudOpacity()
    {
        if (SldHudOpacity is null) return;

        _suppressHudOpacity = true;
        SldHudOpacity.Value = Math.Clamp(MultiplayerSettingsStore.Current.HudOpacity, SldHudOpacity.Minimum, 1);
        _suppressHudOpacity = false;

        UpdateHudOpacityLabel();
    }

    /// <summary>
    /// HUD 透明度即时生效：写进联机配置（<c>Data\multiplayer.json</c>）后，
    /// 让已经开着的 HUD 立刻刷新；还没开过就等下次显示时自然带上。
    /// </summary>
    private void OnHudOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressHudOpacity || !_hudOpacityReady) return;

        var value = Math.Round(e.NewValue, 2);

        MultiplayerSettingsStore.Update(settings => settings.HudOpacity = value);
        MultiplayerHub.ApplyHudOpacity();

        UpdateHudOpacityLabel();
    }

    private void UpdateHudOpacityLabel()
        => LabHudOpacity.Text = $"{(int)Math.Round(SldHudOpacity.Value * 100)}%";

    /// <summary>刷新「游戏 HUD」开关：按钮文案 / 色调与状态说明都跟着实际可见性走。</summary>
    private void RefreshHudToggle()
    {
        if (BtnHudToggle is null) return;

        var visible = MultiplayerHub.HudVisible;

        BtnHudToggle.Content = visible ? Loc.T("关闭游戏 HUD") : Loc.T("打开游戏 HUD");
        BtnHudToggle.Tone = visible ? ButtonTone.Danger : ButtonTone.Solid;

        LabHudStatus.Text = visible
            ? Loc.T("正在显示：可在屏幕上拖动；点浮窗右上角的 × 只是隐藏，这里会同步变回「打开」。")
            : Loc.T("点左边按钮打开置顶浮窗，联机时看状态与对端，也方便先调好看不看清楚。");
    }

    /// <summary>开 / 关游戏内 HUD。不用连接房间也能开，便于调试外观与可读性。</summary>
    private void OnHudToggleClick(object sender, RoutedEventArgs e)
    {
        MultiplayerHub.ToggleHud();
        RefreshHudToggle();
    }

    /// <summary>HUD 在别处被开关（联机页 / 托盘 / 浮窗自己的 ×）时同步按钮状态。可能来自后台线程。</summary>
    private void OnHubStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(RefreshHudToggle);
            return;
        }

        RefreshHudToggle();
    }

    // ————— 樱花FRP 内嵌面板 —————

    /// <summary>
    /// 刷新「樱花FRP 内嵌面板」开关。这个面板依赖本机的 WebView2 运行时，
    /// 没装就直接把按钮禁用并写明原因 —— 樱花 Frp 直连本身不受影响，只是少了个内嵌入口。
    /// </summary>
    private void RefreshSakuraPanel()
    {
        if (BtnSakuraPanel is null) return;

        var available = MultiplayerSakuraPanelWindow.IsRuntimeAvailable();
        var enabled = available && MultiplayerSettingsStore.Current.SakuraPanelEnabled;

        BtnSakuraPanel.Content = enabled ? Loc.T("已启用") : Loc.T("未启用");
        BtnSakuraPanel.Tone = enabled ? ButtonTone.Solid : ButtonTone.Outline;

        // 按钮始终可点：缺 WebView2 时点一下直接给下载页，别留一个没有任何反馈的灰按钮
        BtnSakuraPanel.IsEnabled = true;

        SetSakuraPanelHint(available
                ? enabled
                    ? Loc.T("「樱花 Frp 直连」窗口里会多出「内嵌面板」按钮，可以在启动器里登录樱花FRP、建隧道与看流量。")
                    : Loc.T("打开后，「樱花 Frp 直连」窗口里会多一个「内嵌面板」按钮（默认关闭）。")
                : Loc.T("本机没有 WebView2 运行时，打不开这个面板；点左边的按钮会打开 WebView2 下载页。樱花 Frp 直连照常可用，建隧道去官网 natfrp.com 即可。"),
            warn: !available);
    }

    private void OnSakuraPanelToggleClick(object sender, RoutedEventArgs e)
    {
        if (!MultiplayerSakuraPanelWindow.IsRuntimeAvailable())
        {
            SetSakuraPanelHint(Loc.T("本机没有 WebView2 运行时，内嵌面板打不开；已为你打开 WebView2 下载页，装完再点一次即可。"), warn: true);
            MultiplayerSakuraPanelWindow.OpenRuntimeDownloadPage();
            return;
        }

        var enabled = !MultiplayerSettingsStore.Current.SakuraPanelEnabled;

        MultiplayerSettingsStore.Update(settings => settings.SakuraPanelEnabled = enabled);

        RefreshSakuraPanel();
        Log.Info(Loc.F("樱花FRP 内嵌面板已{0}", (enabled ? Loc.T("开启") : Loc.T("关闭"))));
    }

    private void SetSakuraPanelHint(string message, bool warn)
    {
        LabSakuraPanel.Text = message;
        LabSakuraPanel.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 天气城市 —————

    private void RefreshWeatherCity()
    {
        if (TxtWeatherCity is null) return;

        _suppressWeatherCityChanged = true;
        TxtWeatherCity.Text = SettingsStore.Current.WeatherCity ?? string.Empty;
        _suppressWeatherCityChanged = false;

        RefreshWeatherCityHint();
    }

    private void OnWeatherCityChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressWeatherCityChanged || LabWeatherCityHint is null) return;

        SetWeatherCityHint(Loc.T("有未保存的改动，点「保存城市」后主页才会用它。"), warn: false);
    }

    private void OnSaveWeatherCityClick(object sender, RoutedEventArgs e)
    {
        CommitWeatherCity();
        _ = VerifyWeatherCityAsync(saved: true);
    }

    private void OnCheckWeatherCityClick(object sender, RoutedEventArgs e) => _ = VerifyWeatherCityAsync(saved: false);

    /// <summary>把输入框里的城市写回设置并落盘；没有变化时不做无谓的写文件。</summary>
    private void CommitWeatherCity()
    {
        if (TxtWeatherCity is null) return;

        var city = (TxtWeatherCity.Text ?? string.Empty).Trim();

        if (!string.Equals(city, SettingsStore.Current.WeatherCity ?? string.Empty, StringComparison.Ordinal))
        {
            SettingsStore.Current.WeatherCity = city;
            SettingsStore.Save();

            Log.Info(city.Length == 0 ? Loc.T("已清空天气城市设置") : Loc.F("天气城市已设置为：{0}", city));
        }

        RefreshWeatherCityHint();
    }

    /// <summary>
    /// 用 Open-Meteo 的 geocoding 验证城市名能不能解析出经纬度。
    /// <paramref name="saved"/> 为 true 表示刚点过「保存城市」，提示语里说明已经生效。
    /// </summary>
    private async Task VerifyWeatherCityAsync(bool saved)
    {
        if (TxtWeatherCity is null) return;

        var city = (TxtWeatherCity.Text ?? string.Empty).Trim();

        if (city.Length == 0)
        {
            SetWeatherCityHint(Loc.T("还没填城市名，填好后再验证。"), warn: true);
            return;
        }

        SetWeatherCityHint(Loc.F("正在用 Open-Meteo 解析「{0}」…", city), warn: false);
        BtnSaveWeatherCity.IsEnabled = false;
        BtnCheckWeatherCity.IsEnabled = false;

        try
        {
            var coordinates = await WeatherService.GeocodeAsync(city);

            if (coordinates is null)
            {
                SetWeatherCityHint(WeatherService.LastError ?? Loc.T("城市解析失败，换个写法再试。"), warn: true);
                return;
            }

            var suffix = saved ? Loc.T("已保存，回主页即可看到天气。") : Loc.T("点「保存城市」后主页才会用它。");

            SetWeatherCityHint(
                Loc.F("解析成功：{0}（纬度 {1:0.##}、经度 {2:0.##}）。{3}", city, coordinates.Value.Latitude, coordinates.Value.Longitude, suffix),
                warn: false);
        }
        catch (Exception ex)
        {
            SetWeatherCityHint(Loc.F("验证城市失败：{0}", ex.Message), warn: true);
        }
        finally
        {
            BtnSaveWeatherCity.IsEnabled = true;
            BtnCheckWeatherCity.IsEnabled = true;
        }
    }

    private void RefreshWeatherCityHint()
    {
        if (LabWeatherCityHint is null) return;

        var city = SettingsStore.Current.WeatherCity ?? string.Empty;

        SetWeatherCityHint(string.IsNullOrWhiteSpace(city)
            ? Loc.T("当前未设置城市，主页天气卡会提示去设置。")
            : Loc.F("当前城市：{0}", city), warn: false);
    }

    private void SetWeatherCityHint(string message, bool warn)
    {
        LabWeatherCityHint.Text = message;
        LabWeatherCityHint.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 常用网站 —————

    private void RefreshSites()
    {
        if (ListSites is null) return;

        var links = SettingsStore.Current.SiteLinks;

        ListSites.ItemsSource = links
            .Select((link, index) => new SiteLinkSettingRow(index, link.DisplayName, link.Url))
            .ToList();

        LabSitesEmptyHint.Visibility = links.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        SetSitesHint(links.Count == 0 ? string.Empty : Loc.F("共 {0} 个站点，增删都会立即保存。", links.Count), warn: false);
    }

    private void OnAddSiteClick(object sender, RoutedEventArgs e)
    {
        if (TxtSiteName is null || TxtSiteUrl is null) return;

        var name = (TxtSiteName.Text ?? string.Empty).Trim();
        var url = SiteLinkCatalog.CompleteUrl(TxtSiteUrl.Text);

        if (name.Length == 0 || url.Length == 0)
        {
            SetSitesHint(Loc.T("名称与网址都要填。"), warn: true);
            return;
        }

        if (!SiteLinkCatalog.IsHttpUrl(url))
        {
            SetSitesHint(Loc.F("网址不合法：只支持 http / https 且要有完整主机名（现在是 {0}）。", url), warn: true);
            return;
        }

        var links = SettingsStore.Current.SiteLinks;

        if (links.Any(link => string.Equals(link.Url, url, StringComparison.OrdinalIgnoreCase)))
        {
            SetSitesHint(Loc.T("这个网址已经在列表里了。"), warn: true);
            return;
        }

        links.Add(new SiteLinkSetting { Name = name, Url = url });
        SettingsStore.Save();

        TxtSiteName.Text = string.Empty;
        TxtSiteUrl.Text = string.Empty;

        RefreshSites();
        SetSitesHint(Loc.F("已添加「{0}」。", name), warn: false);

        Log.Info(Loc.F("已添加常用网站：{0}（{1}）", name, url));
    }

    private void OnRemoveSiteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: int index }) return;

        var links = SettingsStore.Current.SiteLinks;
        if (index < 0 || index >= links.Count) return;

        var removed = links[index].DisplayName;

        links.RemoveAt(index);
        SettingsStore.Save();

        RefreshSites();
        SetSitesHint(Loc.F("已移除「{0}」。", removed), warn: false);

        Log.Info(Loc.F("已移除常用网站：{0}", removed));
    }

    private void OnRestoreSitesClick(object sender, RoutedEventArgs e)
    {
        var choice = ChoiceWindow.Ask(Window.GetWindow(this), Loc.T("恢复默认列表"), Loc.T("把常用网站恢复成默认清单？"),
            Loc.T("会覆盖当前列表，替换为项目自带的默认站点（仓库、官网、QQ 群）。"),
            new ChoiceOption(Loc.T("恢复"), "restore", ButtonTone.Danger), new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "restore") return;

        SettingsStore.Current.SiteLinks = SiteLinkCatalog.Defaults();
        SettingsStore.Save();

        RefreshSites();
        SetSitesHint(Loc.F("已恢复默认列表（{0} 个站点）。", SettingsStore.Current.SiteLinks.Count), warn: false);

        Log.Info(Loc.T("常用网站已恢复默认列表"));
    }

    private void SetSitesHint(string message, bool warn)
    {
        LabSitesHint.Text = message;
        LabSitesHint.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 主页背景 —————

    /// <summary>选一张图片 / 动图 / 视频当背景。</summary>
    private void OnPickBackgroundClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("选择主页背景"),
            Filter = Loc.F("图片与视频 ({0})|{1}|所有文件 (*.*)|*.*", BackgroundService.PickPattern, BackgroundService.PickPattern)
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        var result = BackgroundService.ImportFile(dialog.FileName);

        if (!result.Ok)
        {
            SetBackgroundStatus(result.Message, warn: true);
            return;
        }

        ApplyBackgroundImport(result.FileName, result.Message, fromWallpaperPackage: false);
    }

    /// <summary>导入 Wallpaper Engine 壁纸包。解包要调外部进程，期间先禁用按钮等结果。</summary>
    private async void OnImportWallpaperClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("选择 Wallpaper Engine 壁纸包"),
            Filter = Loc.T("壁纸包 (*.pkg;*.mpkg)|*.pkg;*.mpkg|所有文件 (*.*)|*.*")
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        SetBackgroundStatus(Loc.F("正在解包 {0}，请稍候…", Path.GetFileName(dialog.FileName)), warn: false);
        BtnImportWallpaper.IsEnabled = false;

        try
        {
            var result = await WallpaperPackageService.ImportAsync(dialog.FileName);

            if (!result.Ok)
            {
                SetBackgroundStatus(result.Message, warn: true);
                return;
            }

            ApplyBackgroundImport(result.FileName, result.Message, fromWallpaperPackage: true);
        }
        finally
        {
            BtnImportWallpaper.IsEnabled = true;
        }
    }

    private void OnClearBackgroundClick(object sender, RoutedEventArgs e)
    {
        BackgroundService.Clear();

        var background = SettingsStore.Current.Background;
        background.FileName = null;
        background.FromWallpaperPackage = false;
        SettingsStore.Save();

        RefreshBackground();
        ApplyBackgroundToWindow();

        SetBackgroundStatus(Loc.T("已清除背景素材，恢复主题渐变。"), warn: false);
    }

    private void OnBackgroundBlurChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_sliderReady || _suppressSliderChanged) return;

        var radius = (int)Math.Round(e.NewValue);
        if (radius == SettingsStore.Current.Background.BlurRadius) return;

        SettingsStore.Current.Background.BlurRadius = radius;
        SettingsStore.Save();

        RefreshBackgroundLabels();
        ApplyBackgroundToWindow();
    }

    private void OnBackgroundDimChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_sliderReady || _suppressSliderChanged) return;

        var dim = (int)Math.Round(e.NewValue);
        if (dim == SettingsStore.Current.Background.DimPercent) return;

        SettingsStore.Current.Background.DimPercent = dim;
        SettingsStore.Save();

        RefreshBackgroundLabels();
        ApplyBackgroundToWindow();
    }

    /// <summary>导入成功后落盘并立刻生效，不用重启程序。</summary>
    private void ApplyBackgroundImport(string fileName, string message, bool fromWallpaperPackage)
    {
        var background = SettingsStore.Current.Background;

        background.FileName = fileName;
        background.FromWallpaperPackage = fromWallpaperPackage;

        // 顺手进轮播清单：导入即入库，之后想轮播不用再手动加一遍
        if (!background.Playlist.Contains(fileName, StringComparer.OrdinalIgnoreCase))
            background.Playlist.Add(fileName);

        SettingsStore.Save();

        RefreshBackground();
        RefreshBackgroundPageMaterials();
        ApplyBackgroundToWindow();

        SetBackgroundStatus(message, warn: false);
    }

    // ————— 轮播 / 填充 / 视差 —————

    /// <summary>把清单里的某一张设为当前背景。</summary>
    private void OnUseBackgroundClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string fileName }) return;

        var background = SettingsStore.Current.Background;

        background.FileName = fileName;
        background.FromWallpaperPackage = BackgroundService.IsPackageMedia(fileName);
        SettingsStore.Save();

        RefreshBackground();
        ApplyBackgroundToWindow();

        SetBackgroundStatus(Loc.F("已切换背景：{0}", Path.GetFileName(fileName)), warn: false);
    }

    /// <summary>从轮播清单与素材库里移除一张。</summary>
    private void OnRemoveBackgroundClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string fileName }) return;

        var background = SettingsStore.Current.Background;

        background.Playlist.RemoveAll(name => string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase));

        var wasCurrent = string.Equals(background.FileName, fileName, StringComparison.OrdinalIgnoreCase);

        if (!BackgroundService.Delete(fileName))
            SetBackgroundStatus(Loc.T("这一张正被占用删不掉（多半是正在播放的视频），已先从清单里移除。"), warn: true);

        // 当前背景被删了：顺位到清单第一张，没有就回到主题渐变
        if (wasCurrent)
        {
            background.FileName = background.Playlist.FirstOrDefault();
            background.FromWallpaperPackage = BackgroundService.IsPackageMedia(background.FileName);
        }

        SettingsStore.Save();

        RefreshBackground();
        RefreshBackgroundPageMaterials();
        ApplyBackgroundToWindow();
    }

    private void OnToggleRotateClick(object sender, RoutedEventArgs e)
    {
        var background = SettingsStore.Current.Background;

        background.RotateEnabled = !background.RotateEnabled;
        SettingsStore.Save();

        RefreshBackground();
        ApplyBackgroundToWindow();

        SetBackgroundStatus(background.RotateEnabled
            ? Loc.F("已开启轮播：每 {0} 秒换下一张。", background.RotateSeconds)
            : Loc.T("已关闭轮播。"), warn: false);
    }

    private void OnRotateIntervalChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_sliderReady || _suppressSliderChanged) return;

        var seconds = (int)Math.Round(e.NewValue);
        if (seconds == SettingsStore.Current.Background.RotateSeconds) return;

        SettingsStore.Current.Background.RotateSeconds = seconds;
        SettingsStore.Save();

        RefreshBackgroundLabels();
        ApplyBackgroundToWindow();
    }

    private void OnToggleShuffleClick(object sender, RoutedEventArgs e)
    {
        var background = SettingsStore.Current.Background;

        background.RotateShuffle = !background.RotateShuffle;
        SettingsStore.Save();

        RefreshBackground();
        ApplyBackgroundToWindow();
    }

    private void OnBackgroundFillClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!Enum.TryParse<BackgroundFill>(tag, out var fill)) return;

        SettingsStore.Current.Background.Fill = fill;
        SettingsStore.Save();

        RefreshBackground();
        ApplyBackgroundToWindow();
    }

    private void OnToggleParallaxClick(object sender, RoutedEventArgs e)
    {
        var background = SettingsStore.Current.Background;

        background.Parallax = !background.Parallax;
        SettingsStore.Save();

        RefreshBackground();
        ApplyBackgroundToWindow();
    }

    // ————— 每页独立背景 —————

    /// <summary>「该页背景」下拉里代表「跟随全局」的那一项（属性：随界面语言变化）。</summary>
    private static string FollowGlobalLabel => Loc.T("跟随全局");

    /// <summary>支持独立背景的页面：标识与显示名。标识要与 MainWindow.PageKey 一致。属性：标签随界面语言变化。</summary>
    private static (string Key, string Label)[] BackgroundPages =>
    [
        ("home", Loc.T("主页")),
        ("instances", Loc.T("游戏实例")),
        ("packages", Loc.T("实例管理")),
        ("multiplayer", Loc.T("联机")),
        ("download", Loc.T("下载")),
        ("log", Loc.T("运行日志")),
        ("settings", Loc.T("设置"))
    ];

    private bool _suppressBackgroundPage;

    /// <summary>填「页面」下拉；构造时调一次。</summary>
    private void BuildBackgroundPageList()
    {
        if (CmbBgPage is null) return;

        _suppressBackgroundPage = true;

        CmbBgPage.ItemsSource = BackgroundPages.Select(page => page.Label).ToList();
        CmbBgPage.SelectedIndex = 0;

        _suppressBackgroundPage = false;

        RefreshBackgroundPageMaterials();
    }

    /// <summary>按当前选中的页面刷新「该页背景」下拉：跟随全局 + 素材库。</summary>
    private void RefreshBackgroundPageMaterials()
    {
        if (CmbBgPageMaterial is null) return;

        var background = SettingsStore.Current.Background;
        var key = SelectedBackgroundPageKey();

        var items = new List<string> { FollowGlobalLabel };
        items.AddRange(BackgroundService.ListLibrary());

        _suppressBackgroundPage = true;

        CmbBgPageMaterial.ItemsSource = items;

        var current = background.PageOverrides.TryGetValue(key, out var configured) ? configured : null;
        CmbBgPageMaterial.SelectedItem = current is not null && items.Contains(current) ? current : FollowGlobalLabel;

        _suppressBackgroundPage = false;
    }

    private string SelectedBackgroundPageKey()
    {
        var index = CmbBgPage.SelectedIndex;
        return index >= 0 && index < BackgroundPages.Length ? BackgroundPages[index].Key : "home";
    }

    private void OnBackgroundPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBackgroundPage) return;
        RefreshBackgroundPageMaterials();
    }

    private void OnBackgroundPageMaterialChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBackgroundPage) return;
        if (CmbBgPageMaterial.SelectedItem is not string selected) return;

        var background = SettingsStore.Current.Background;
        var key = SelectedBackgroundPageKey();

        if (selected == FollowGlobalLabel) background.PageOverrides.Remove(key);
        else background.PageOverrides[key] = selected;

        SettingsStore.Save();
        ApplyBackgroundToWindow();

        var label = BackgroundPages.First(page => page.Key == key).Label;

        SetBackgroundStatus(selected == FollowGlobalLabel
            ? Loc.F("「{0}」已改为跟随全局背景。", label)
            : Loc.F("「{0}」已改用：{1}", label, selected), warn: false);
    }

    /// <summary>让主窗口按最新设置重铺背景。</summary>
    private void ApplyBackgroundToWindow()
        => (Window.GetWindow(this) as MainWindow)?.ApplyBackground();

    private void RefreshBackground()
    {
        var background = SettingsStore.Current.Background;

        _suppressSliderChanged = true;
        SldBlur.Value = Math.Clamp(background.BlurRadius, 0, 30);
        SldDim.Value = Math.Clamp(background.DimPercent, 0, 80);
        SldRotateInterval.Value = background.RotateSeconds;
        _suppressSliderChanged = false;

        var path = BackgroundService.ResolveExistingFile(background.FileName);

        if (path is null)
        {
            LabBackground.Text = string.IsNullOrWhiteSpace(background.FileName)
                ? Loc.T("未设置，使用主题渐变。")
                : Loc.T("原先的素材已丢失，请重新选择。");
        }
        else
        {
            var kind = BackgroundService.DescribeKind(BackgroundService.DetectKind(path));

            LabBackground.Text = Loc.F("当前：{0}　{1}", kind, Path.GetFileName(path)) +
                                 (background.FromWallpaperPackage ? Loc.T("（来自壁纸包）") : string.Empty);
        }

        // 轮播清单：只列素材还在的
        var playlist = background.Playlist
            .Where(name => BackgroundService.ResolveExistingFile(name) is not null)
            .ToList();

        PanBackgroundList.ItemsSource = playlist
            .Select(name => new BackgroundRow(name, string.Equals(name, background.FileName, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        LabBackgroundListEmpty.Visibility = playlist.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // 已导入壁纸：普通素材 + 壁纸包里解出的全部素材，统一在这里切换
        var library = new List<WallpaperLibraryRow>();

        foreach (var name in BackgroundService.ListLibrary())
        {
            if (BackgroundService.IsPackageMedia(name)) continue;

            var libraryPath = BackgroundService.ResolveExistingFile(name);
            if (libraryPath is null) continue;

            library.Add(new WallpaperLibraryRow(
                name,
                Path.GetFileName(name),
                BackgroundService.DescribeKind(BackgroundService.DetectKind(libraryPath)),
                string.Equals(name, background.FileName, StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var media in WallpaperPackageService.ListMedia())
        {
            library.Add(new WallpaperLibraryRow(
                media.RelativePath,
                $"{media.PackageName} / {media.Title}",
                BackgroundService.DescribeKind(media.Kind),
                string.Equals(media.RelativePath, background.FileName, StringComparison.OrdinalIgnoreCase)));
        }

        PanWallpaperLibrary.ItemsSource = library;
        LabWallpaperLibraryEmpty.Visibility = library.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        BtnRotate.Content = background.RotateEnabled ? Loc.T("已开启") : Loc.T("已关闭");
        BtnRotate.Tone = background.RotateEnabled ? ButtonTone.Solid : ButtonTone.Outline;

        BtnRotateShuffle.Content = background.RotateShuffle ? Loc.T("随机") : Loc.T("顺序");
        BtnRotateShuffle.Tone = background.RotateShuffle ? ButtonTone.Solid : ButtonTone.Outline;

        BtnFillCover.Tone = FillTone(BackgroundFill.Cover);
        BtnFillFit.Tone = FillTone(BackgroundFill.Fit);
        BtnFillStretch.Tone = FillTone(BackgroundFill.Fill);
        BtnFillTile.Tone = FillTone(BackgroundFill.Tile);

        BtnParallax.Content = background.Parallax ? Loc.T("已开启") : Loc.T("已关闭");
        BtnParallax.Tone = background.Parallax ? ButtonTone.Solid : ButtonTone.Outline;

        RefreshBackgroundLabels();

        ButtonTone FillTone(BackgroundFill fill)
            => background.Fill == fill ? ButtonTone.Solid : ButtonTone.Outline;
    }

    private void RefreshBackgroundLabels()
    {
        var background = SettingsStore.Current.Background;

        LabBlur.Text = background.BlurRadius <= 0 ? Loc.T("关闭") : background.BlurRadius.ToString();
        LabDim.Text = $"{background.DimPercent}%";
        LabRotateInterval.Text = Loc.F("{0} 秒", background.RotateSeconds);
    }

    private void SetBackgroundStatus(string message, bool warn)
    {
        LabBackgroundStatus.Text = message;
        LabBackgroundStatus.SetResourceReference(TextBlock.ForegroundProperty,
            warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 背景音乐 —————

    private void OnBgmToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;

        var bgm = SettingsStore.Current.Bgm;
        var enabledChanged = false;

        switch (tag)
        {
            case "Enabled":
                bgm.Enabled = !bgm.Enabled;
                enabledChanged = true;
                break;

            case "Loop":
                bgm.Loop = !bgm.Loop;
                break;

            case "Shuffle":
                bgm.Shuffle = !bgm.Shuffle;
                break;

            default:
                return;
        }

        SettingsStore.Save();
        RefreshMusic();

        // 开关一改就启停播放，不用再点播放按钮
        if (enabledChanged) BgmPlayer.ApplyEnabled();
    }

    private void OnBgmPlayPauseClick(object sender, RoutedEventArgs e)
    {
        BgmPlayer.TogglePlayPause();
        RefreshMusic();
    }

    private void OnBgmPreviousClick(object sender, RoutedEventArgs e)
    {
        BgmPlayer.Previous();
        RefreshMusic();
    }

    private void OnBgmNextClick(object sender, RoutedEventArgs e)
    {
        BgmPlayer.Next();
        RefreshMusic();
    }

    private void OnBgmVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_sliderReady || _suppressSliderChanged) return;

        var volume = (int)Math.Round(e.NewValue);
        if (volume == SettingsStore.Current.Bgm.Volume) return;

        SettingsStore.Current.Bgm.Volume = volume;
        SettingsStore.Save();

        BgmPlayer.ApplyVolume();
        RefreshMusicLabels();
    }

    private void OnBgmAddClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("添加背景音乐"),
            Multiselect = true,
            Filter = Loc.F("音频文件 ({0})|{1}|所有文件 (*.*)|*.*", BgmPlayer.PickPattern, BgmPlayer.PickPattern)
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        var (added, skipped) = BgmPlayer.AddTracks(dialog.FileNames);

        SetBgmHint(skipped == 0
                ? Loc.F("已添加 {0} 首曲目。", added)
                : Loc.F("已添加 {0} 首，跳过 {1} 首（重复、格式不支持或文件不存在）。", added, skipped),
            warn: added == 0 && skipped > 0);

        RefreshMusic();
    }

    private void OnBgmRemoveRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: int index }) return;

        BgmPlayer.RemoveTrack(index);
        RefreshMusic();
    }

    private void OnBgmRemoveCurrentClick(object sender, RoutedEventArgs e)
    {
        var bgm = SettingsStore.Current.Bgm;

        if (bgm.Playlist.Count == 0)
        {
            SetBgmHint(Loc.T("播放列表是空的。"), warn: true);
            return;
        }

        BgmPlayer.RemoveTrack(Math.Clamp(bgm.CurrentIndex, 0, bgm.Playlist.Count - 1));
        RefreshMusic();
    }

    /// <summary>播放器状态变化（换曲、暂停、失败跳过）时刷新界面。</summary>
    private void OnBgmStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(RefreshMusic);
            return;
        }

        RefreshMusic();
    }

    private void RefreshMusic()
    {
        var bgm = SettingsStore.Current.Bgm;

        _suppressSliderChanged = true;
        SldVolume.Value = Math.Clamp(bgm.Volume, 0, 100);
        _suppressSliderChanged = false;

        BtnBgmEnabled.Content = bgm.Enabled ? Loc.T("已启用") : Loc.T("已关闭");
        BtnBgmEnabled.Tone = bgm.Enabled ? ButtonTone.Solid : ButtonTone.Outline;

        BtnBgmLoop.Content = bgm.Loop ? Loc.T("循环：开") : Loc.T("循环：关");
        BtnBgmLoop.Tone = bgm.Loop ? ButtonTone.Solid : ButtonTone.Outline;

        BtnBgmShuffle.Content = bgm.Shuffle ? Loc.T("随机：开") : Loc.T("随机：关");
        BtnBgmShuffle.Tone = bgm.Shuffle ? ButtonTone.Solid : ButtonTone.Outline;

        BtnBgmPlayPause.Content = BgmPlayer.IsPlaying ? Loc.T("暂停") : Loc.T("播放");
        BtnBgmPlayPause.IsEnabled = bgm.Playlist.Count > 0;

        var index = Math.Clamp(bgm.CurrentIndex, 0, Math.Max(0, bgm.Playlist.Count - 1));
        var playing = BgmPlayer.CurrentTrackName;

        LabBgmNow.Text = !string.IsNullOrEmpty(playing)
            ? $"{(BgmPlayer.IsPlaying ? Loc.T("正在播放") : Loc.T("当前曲目"))}：{playing}（{index + 1}/{bgm.Playlist.Count}）"
            : bgm.Playlist.Count == 0
                ? Loc.T("播放列表为空，先添加曲目。")
                : Loc.T("未播放");

        ListBgm.ItemsSource = bgm.Playlist
            .Select((path, i) => new BgmTrackRow(i, path, i == bgm.CurrentIndex))
            .ToList();

        RefreshMusicLabels();
    }

    private void RefreshMusicLabels() => LabVolume.Text = $"{SettingsStore.Current.Bgm.Volume}%";

    private void SetBgmHint(string message, bool warn)
    {
        LabBgmHint.Text = message;
        LabBgmHint.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 界面布局 —————

    /// <summary>打开布局编辑器。窗口是模态的，回来时刷新方案名显示。</summary>
    private void OnOpenLayoutEditorClick(object sender, RoutedEventArgs e)
    {
        LayoutEditorWindow.Open(Window.GetWindow(this));
        RefreshLayout();
    }

    private void OnResetLayoutClick(object sender, RoutedEventArgs e)
    {
        LayoutStore.EnsureLoaded(LayoutElements.Ids);

        var choice = ChoiceWindow.Ask(Window.GetWindow(this), Loc.T("恢复默认布局"), Loc.T("把界面布局恢复成默认？"),
            Loc.T("会清空「默认布局」方案里的自定义顺序、显隐与名称，并切回默认布局；自己存的其它方案不受影响。"),
            new ChoiceOption(Loc.T("恢复"), "restore", ButtonTone.Danger), new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "restore") return;

        LayoutStore.RestoreDefault(LayoutElements.Ids);
        ApplyLayoutToWindow();
        RefreshLayout();

        SetLayoutStatus(Loc.T("已恢复默认布局。"));
        Log.Info(Loc.T("界面布局已恢复默认"));
    }

    private void RefreshLayout()
    {
        if (LabLayoutScheme is null) return;

        LayoutStore.EnsureLoaded(LayoutElements.Ids);

        var active = LayoutStore.Active;
        var overridden = active.Items.Count(item => !string.IsNullOrWhiteSpace(item.DisplayName) || !item.Visible);

        LabLayoutScheme.Text = Loc.F("当前方案：{0}（共 {1} 套）", active.Name, LayoutStore.All.Count) +
                               (overridden == 0 ? Loc.T("，未做任何调整。") : Loc.F("，已调整 {0} 项。", overridden));

        RefreshWidgetToggles();
    }

    // ————— 主页设置：显示模式 —————

    /// <summary>主页显示模式：默认 / 简洁，按钮实心表示当前选中。</summary>
    private void RefreshHomeMode()
    {
        if (BtnHomeModeDefault is null) return;

        var simple = SettingsStore.Current.HomeMode == HomeMode.Simple;

        BtnHomeModeDefault.Tone = simple ? ButtonTone.Outline : ButtonTone.Solid;
        BtnHomeModeSimple.Tone = simple ? ButtonTone.Solid : ButtonTone.Outline;

        LabHomeModeHint.Text = simple
            ? Loc.T("当前：简洁模式 —— 主页只留右下角启动入口，其余留空；没设壁纸时显示跟随主题的渐变色。")
            : Loc.T("当前：默认模式 —— 完整主页。");
    }

    private void OnHomeModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!Enum.TryParse<HomeMode>(tag, out var mode)) return;

        SettingsStore.Current.HomeMode = mode;
        SettingsStore.Save();

        // 主页在切回去时会走 OnEnter → Refresh，按新模式重排，这里不必强刷
        RefreshHomeMode();

        Log.Info(Loc.F("主页显示模式已切换为 {0}", mode));
    }

    // ————— 主页内容：新闻面板 —————

    /// <summary>新闻面板的两个开关：普通模式一项、简洁模式一项。广告位固定展示，没有开关。</summary>
    private void RefreshHomeContentToggles()
    {
        if (BtnShowNews is null) return;

        SyncToggle(BtnShowNews, Loc.T("新闻面板"), SettingsStore.Current.ShowNewsPanel);
        SyncToggle(BtnShowNewsSimple, Loc.T("简洁模式也显示新闻"), SettingsStore.Current.ShowNewsInSimpleMode);
        SyncToggle(BtnFestivalEffects, Loc.T("节日特效"), SettingsStore.Current.FestivalEffectsEnabled);

        static void SyncToggle(OutlineButton button, string name, bool on)
        {
            button.Content = $"{name}：{(on ? Loc.T("已开启") : Loc.T("已关闭"))}";
            button.Tone = on ? ButtonTone.Solid : ButtonTone.Outline;
        }
    }

    private void OnHomeContentToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;

        switch (tag)
        {
            case "News":
                SettingsStore.Current.ShowNewsPanel = !SettingsStore.Current.ShowNewsPanel;
                break;

            case "NewsSimple":
                SettingsStore.Current.ShowNewsInSimpleMode = !SettingsStore.Current.ShowNewsInSimpleMode;
                break;

            case "FestivalEffects":
                SettingsStore.Current.FestivalEffectsEnabled = !SettingsStore.Current.FestivalEffectsEnabled;
                break;

            default:
                return;
        }

        SettingsStore.Save();
        RefreshHomeContentToggles();

        if (tag == "FestivalEffects")
        {
            // 装饰层在主窗口全局，立即按新开关启停，不用等重启或回主页
            (Window.GetWindow(this) as MainWindow)?.RefreshFestivalEffects();
            Log.Info(Loc.F("节日特效开关已切换：{0}", SettingsStore.Current.FestivalEffectsEnabled ? Loc.T("开启") : Loc.T("关闭")));
            return;
        }

        Log.Info(Loc.F("主页新闻面板开关已切换：{0}", tag));
    }

    // ————— 主页附加小组件（时钟 / 便签 / 快捷启动 / 音乐控制） —————

    /// <summary>构造期与刷新期不让文本框的改动回写。</summary>
    private bool _suppressExtraWidgetChanged;

    /// <summary>构造期与刷新期不让问候语文本框的改动回写。</summary>
    private bool _suppressGreetingChanged;

    /// <summary>刷新附加小组件的开关与文本。构造与进页面时各调一次。</summary>
    private void RefreshExtraWidgets()
    {
        if (BtnExtraClock is null) return;

        var extras = SettingsStore.Current.ExtraWidgets;

        SyncToggle(BtnExtraClock, Loc.T("时钟"), extras.Clock);
        SyncToggle(BtnExtraMemo, Loc.T("便签"), extras.Memo);
        SyncToggle(BtnExtraMusic, Loc.T("音乐"), extras.Music);
        SyncToggle(BtnExtraTodo, Loc.T("待办"), extras.Todo);
        SyncToggle(BtnExtraCountdown, Loc.T("倒计时"), extras.Countdown);
        SyncToggle(BtnExtraSystem, Loc.T("系统状态"), extras.SystemStatus);
        SyncToggle(BtnExtraGameStats, Loc.T("游戏数据"), extras.GameStats);

        BtnClock24.Content = extras.Clock24Hour ? Loc.T("24 小时制") : Loc.T("12 小时制");
        BtnClock24.Tone = extras.Clock24Hour ? ButtonTone.Solid : ButtonTone.Outline;

        BtnClockDate.Content = extras.ClockShowDate ? Loc.T("显示日期") : Loc.T("隐藏日期");
        BtnClockDate.Tone = extras.ClockShowDate ? ButtonTone.Solid : ButtonTone.Outline;

        _suppressExtraWidgetChanged = true;

        TxtMemoTitle.Text = extras.MemoTitle;
        TxtMemoText.Text = extras.MemoText;

        _suppressExtraWidgetChanged = false;

        _suppressGreetingChanged = true;
        TxtGreetingName.Text = SettingsStore.Current.HomeGreetingName;
        TxtGreetingCustom.Text = SettingsStore.Current.HomeGreetingText;
        _suppressGreetingChanged = false;

        RefreshCountdownSettings();

        static void SyncToggle(OutlineButton button, string name, bool on)
        {
            button.Content = $"{name}：{(on ? Loc.T("已开启") : Loc.T("已关闭"))}";
            button.Tone = on ? ButtonTone.Solid : ButtonTone.Outline;
        }
    }

    private void OnExtraWidgetToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;

        var extras = SettingsStore.Current.ExtraWidgets;

        switch (tag)
        {
            case "Clock": extras.Clock = !extras.Clock; break;
            case "Memo": extras.Memo = !extras.Memo; break;
            case "Music": extras.Music = !extras.Music; break;
            case "Todo": extras.Todo = !extras.Todo; break;
            case "Countdown": extras.Countdown = !extras.Countdown; break;
            case "SystemStatus": extras.SystemStatus = !extras.SystemStatus; break;
            case "GameStats": extras.GameStats = !extras.GameStats; break;
            default: return;
        }

        SettingsStore.Save();
        RefreshExtraWidgets();

        Log.Info(Loc.F("主页附加小组件已切换：{0}", tag));
    }

    // ————— 主页问候语 —————

    private void OnGreetingTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressGreetingChanged) return;

        SettingsStore.Current.HomeGreetingName = TxtGreetingName.Text;
        SettingsStore.Current.HomeGreetingText = TxtGreetingCustom.Text;
    }

    private void CommitGreetingText()
    {
        if (TxtGreetingName is null || TxtGreetingCustom is null) return;

        SettingsStore.Current.HomeGreetingName = TxtGreetingName.Text;
        SettingsStore.Current.HomeGreetingText = TxtGreetingCustom.Text;
    }

    // ————— 倒计时事件 —————

    private void RefreshCountdownSettings()
    {
        if (PanCountdownSettings is null) return;

        var items = SettingsStore.Current.ExtraWidgets.CountdownItems ?? [];
        var rows = new List<CountdownSettingRow>();

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item is null || string.IsNullOrWhiteSpace(item.Name)) continue;

            var daysText = DateTime.TryParseExact((item.Date ?? string.Empty).Trim(),
                ["yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? FormatCountdownDays((date.Date - DateTime.Today).Days)
                : Loc.T("日期格式无效");

            rows.Add(new CountdownSettingRow
            {
                Index = i,
                Text = $"{item.Name} · {item.Date}",
                DaysText = daysText
            });
        }

        PanCountdownSettings.ItemsSource = rows;
        LabCountdownHint.Text = rows.Count == 0
            ? Loc.T("还没有倒计时事件：填名称与日期（yyyy-MM-dd）后点「添加事件」。")
            : Loc.T("主页倒计时会显示最近一个未过期事件；日期格式为 yyyy-MM-dd。");
    }

    private static string FormatCountdownDays(int days)
    {
        if (days < 0) return Loc.T("已过去");
        if (days == 0) return Loc.T("就是今天");
        return Loc.F("{0} 天后", days);
    }

    private void OnAddCountdownClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var name = TxtCountdownName.Text.Trim();
        var dateText = TxtCountdownDate.Text.Trim();

        if (name.Length == 0)
        {
            ChoiceWindow.Warn(owner, Loc.T("添加倒计时事件"), Loc.T("请填写事件名称。"));
            return;
        }

        if (!DateTime.TryParseExact(dateText, ["yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            ChoiceWindow.Warn(owner, Loc.T("添加倒计时事件"),
                Loc.T("日期格式不正确，请按 yyyy-MM-dd 填写，例如 2026-12-31。"));
            return;
        }

        var extras = SettingsStore.Current.ExtraWidgets;
        var items = extras.CountdownItems ??= [];

        items.Add(new CountdownItemSetting
        {
            Name = name.Length > 40 ? name[..40] : name,
            Date = date.ToString("yyyy-MM-dd")
        });

        SettingsStore.Save();
        TxtCountdownName.Text = string.Empty;
        TxtCountdownDate.Text = string.Empty;
        RefreshCountdownSettings();
    }

    private void OnDeleteCountdownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: CountdownSettingRow row }) return;

        var items = SettingsStore.Current.ExtraWidgets.CountdownItems;
        if (items is null || row.Index < 0 || row.Index >= items.Count) return;

        items.RemoveAt(row.Index);
        SettingsStore.Save();
        RefreshCountdownSettings();
    }

    private void OnClockFormatClick(object sender, RoutedEventArgs e)
    {
        var extras = SettingsStore.Current.ExtraWidgets;

        extras.Clock24Hour = !extras.Clock24Hour;
        SettingsStore.Save();
        RefreshExtraWidgets();
    }

    private void OnClockDateClick(object sender, RoutedEventArgs e)
    {
        var extras = SettingsStore.Current.ExtraWidgets;

        extras.ClockShowDate = !extras.ClockShowDate;
        SettingsStore.Save();
        RefreshExtraWidgets();
    }

    /// <summary>便签与快捷启动的文本：编辑时先记进内存，离开设置页统一落盘。</summary>
    private void OnExtraTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressExtraWidgetChanged) return;

        CaptureExtraWidgetText();
    }

    private void CaptureExtraWidgetText()
    {
        var extras = SettingsStore.Current.ExtraWidgets;

        extras.MemoTitle = TxtMemoTitle.Text;
        extras.MemoText = TxtMemoText.Text;
    }

    private void CommitExtraWidgets()
    {
        if (TxtMemoTitle is null) return;

        CaptureExtraWidgetText();
        CommitGreetingText();
        SettingsStore.Save();
    }

    // ————— 性能 —————

    private bool _performanceReady;

    private void RefreshPerformance()
    {
        if (BtnPerformanceMode is null) return;

        _performanceReady = false;
        var settings = SettingsStore.Current;

        Sync(BtnPerformanceMode,
            settings.PerformanceMode ? Loc.T("性能模式：已开启") : Loc.T("性能模式：已关闭"),
            settings.PerformanceMode);
        Sync(BtnBackgroundHomeOnly,
            settings.PauseBackgroundOutsideHome ? Loc.T("背景仅主页播放：已开启") : Loc.T("背景仅主页播放：已关闭"),
            settings.PauseBackgroundOutsideHome);

        Sync(BtnFpsUnlimited, Loc.T("不限"), settings.AnimationFrameRateLimit == 0);
        Sync(BtnFps30, "30 fps", settings.AnimationFrameRateLimit == 30);
        Sync(BtnFps60, "60 fps", settings.AnimationFrameRateLimit == 60);

        Sync(BtnRecyclePages,
            settings.RecycleHiddenPages ? Loc.T("离屏页面自动回收：已开启") : Loc.T("离屏页面自动回收：已关闭"),
            settings.RecycleHiddenPages);

        var limitButtons = new[] { BtnPageCache0, BtnPageCache1, BtnPageCache2, BtnPageCache3, BtnPageCache4 };
        for (var i = 0; i < limitButtons.Length; i++)
        {
            var text = i == 0 ? Loc.T("不保留") : Loc.F("保留 {0} 个", i);
            Sync(limitButtons[i], text, i == settings.HiddenPageCacheLimit);
        }

        Sync(BtnLogDebug, Loc.T("调试（最详细）"), settings.LogMinLevel <= LogLevel.Debug);
        Sync(BtnLogInfo, Loc.T("普通"), settings.LogMinLevel == LogLevel.Info);
        Sync(BtnLogWarn, Loc.T("仅重要（错误与警告）"), settings.LogMinLevel is LogLevel.Warning or LogLevel.Error or LogLevel.Fatal);

        _performanceReady = true;

        static void Sync(OutlineButton button, string text, bool active)
        {
            button.Content = text;
            button.Tone = active ? ButtonTone.Solid : ButtonTone.Outline;
        }
    }

    private void OnPerformanceModeClick(object sender, RoutedEventArgs e)
    {
        if (!_performanceReady) return;

        var settings = SettingsStore.Current;
        settings.PerformanceMode = !settings.PerformanceMode;
        SettingsStore.Save();

        RefreshPerformance();
        (Window.GetWindow(this) as MainWindow)?.RefreshPerformanceSettings();
        Log.Info(settings.PerformanceMode ? Loc.T("已开启性能模式") : Loc.T("已关闭性能模式"));
    }

    private void OnBackgroundHomeOnlyClick(object sender, RoutedEventArgs e)
    {
        if (!_performanceReady) return;

        var settings = SettingsStore.Current;
        settings.PauseBackgroundOutsideHome = !settings.PauseBackgroundOutsideHome;
        SettingsStore.Save();

        RefreshPerformance();
        (Window.GetWindow(this) as MainWindow)?.RefreshPerformanceSettings();
    }

    private void OnFpsLimitClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !int.TryParse(tag, out var limit)) return;

        SettingsStore.Current.AnimationFrameRateLimit = limit;
        SettingsStore.Save();
        RefreshPerformance();
    }

    private void OnRecyclePagesClick(object sender, RoutedEventArgs e)
    {
        if (!_performanceReady) return;

        var settings = SettingsStore.Current;
        settings.RecycleHiddenPages = !settings.RecycleHiddenPages;
        SettingsStore.Save();
        RefreshPerformance();
    }

    private void OnPageCacheLimitClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !int.TryParse(tag, out var limit)) return;

        SettingsStore.Current.HiddenPageCacheLimit = limit;
        SettingsStore.Save();
        RefreshPerformance();
    }

    private void OnLogLevelClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } || !int.TryParse(tag, out var value)) return;

        SettingsStore.Current.LogMinLevel = (LogLevel)Math.Clamp(value, 0, 5);
        SettingsStore.Save();
        App.ApplyLogLevel();
        RefreshPerformance();

        Log.Info(Loc.F("日志级别已切换为 {0}", SettingsStore.Current.LogMinLevel));
    }

    // ————— 窗口与音效 —————

    /// <summary>构造期与刷新期不让标题文本框的改动回写。</summary>
    private bool _suppressLookChanged;

    /// <summary>刷新自定义标题与三个素材的状态。</summary>
    private void RefreshLook()
    {
        if (TxtWindowTitle is null) return;

        _suppressLookChanged = true;
        TxtWindowTitle.Text = SettingsStore.Current.WindowTitle;
        _suppressLookChanged = false;

        var settings = SettingsStore.Current;

        LabIconStatus.Text = DescribeLookFile(settings.WindowIconFile, Loc.T("当前：内置图标"));
        LabStartSoundStatus.Text = DescribeLookFile(settings.StartupSoundFile, Loc.T("当前：不播放"));
        LabStopSoundStatus.Text = DescribeLookFile(settings.ShutdownSoundFile, Loc.T("当前：不播放"));

        BtnClearIcon.IsEnabled = !string.IsNullOrWhiteSpace(settings.WindowIconFile);
        BtnClearStartSound.IsEnabled = !string.IsNullOrWhiteSpace(settings.StartupSoundFile);
        BtnClearStopSound.IsEnabled = !string.IsNullOrWhiteSpace(settings.ShutdownSoundFile);

        BtnLaunchWindowNone.Tone = settings.AfterLaunchWindowBehavior == LaunchWindowBehavior.None ? ButtonTone.Solid : ButtonTone.Outline;
        BtnLaunchWindowMinimize.Tone = settings.AfterLaunchWindowBehavior == LaunchWindowBehavior.Minimize ? ButtonTone.Solid : ButtonTone.Outline;
        BtnLaunchWindowTray.Tone = settings.AfterLaunchWindowBehavior == LaunchWindowBehavior.MinimizeToTray ? ButtonTone.Solid : ButtonTone.Outline;

        BtnRestoreAfterGameExit.Content = settings.RestoreWindowAfterGameExit
            ? Loc.T("游戏退出后恢复窗口：已开启")
            : Loc.T("游戏退出后恢复窗口：已关闭");
        BtnRestoreAfterGameExit.Tone = settings.RestoreWindowAfterGameExit ? ButtonTone.Solid : ButtonTone.Outline;
    }

    private void OnLaunchWindowBehaviorClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!Enum.TryParse<LaunchWindowBehavior>(tag, out var behavior)) return;

        SettingsStore.Current.AfterLaunchWindowBehavior = behavior;
        SettingsStore.Save();
        RefreshLook();
    }

    private void OnRestoreAfterGameExitClick(object sender, RoutedEventArgs e)
    {
        SettingsStore.Current.RestoreWindowAfterGameExit = !SettingsStore.Current.RestoreWindowAfterGameExit;
        SettingsStore.Save();
        RefreshLook();
    }

    private static string DescribeLookFile(string? fileName, string emptyText)
        => CustomizationService.Resolve(fileName) is { } path ? Loc.F("当前：{0}", Path.GetFileName(path)) : emptyText;

    /// <summary>标题是边打边预览的，这里只记进内存，离开设置页时统一落盘。</summary>
    private void OnWindowTitleChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressLookChanged) return;

        SettingsStore.Current.WindowTitle = TxtWindowTitle.Text;
        ApplyCustomizationToWindow();
    }

    private void OnPickIconClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("选择窗口图标"),
            Filter = Loc.F("图片 ({0})|{1}|所有文件 (*.*)|*.*", CustomizationService.IconPattern, CustomizationService.IconPattern)
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        if (CustomizationService.Import(dialog.FileName, "icon") is not { } name)
        {
            SetLookStatus(Loc.T("导入图标失败，换一张图试试。"), warn: true);
            return;
        }

        SettingsStore.Current.WindowIconFile = name;
        SettingsStore.Save();

        RefreshLook();
        ApplyCustomizationToWindow();
    }

    private void OnClearIconClick(object sender, RoutedEventArgs e)
    {
        CustomizationService.Delete(SettingsStore.Current.WindowIconFile);
        SettingsStore.Current.WindowIconFile = string.Empty;
        SettingsStore.Save();

        RefreshLook();
        ApplyCustomizationToWindow();
    }

    private void OnPickStartSoundClick(object sender, RoutedEventArgs e) => PickSound(startup: true);

    private void OnPickStopSoundClick(object sender, RoutedEventArgs e) => PickSound(startup: false);

    private void PickSound(bool startup)
    {
        var dialog = new OpenFileDialog
        {
            Title = startup ? Loc.T("选择启动音效") : Loc.T("选择关闭音效"),
            Filter = Loc.F("音频 ({0})|{1}|所有文件 (*.*)|*.*", CustomizationService.SoundPattern, CustomizationService.SoundPattern)
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        if (CustomizationService.Import(dialog.FileName, startup ? "startup" : "shutdown") is not { } name)
        {
            SetLookStatus(Loc.T("导入音效失败，换一个文件试试。"), warn: true);
            return;
        }

        if (startup) SettingsStore.Current.StartupSoundFile = name;
        else SettingsStore.Current.ShutdownSoundFile = name;

        SettingsStore.Save();
        RefreshLook();

        // 立刻试听
        CustomizationService.PlaySound(name);
    }

    private void OnClearStartSoundClick(object sender, RoutedEventArgs e) => ClearSound(startup: true);

    private void OnClearStopSoundClick(object sender, RoutedEventArgs e) => ClearSound(startup: false);

    private void ClearSound(bool startup)
    {
        if (startup)
        {
            CustomizationService.Delete(SettingsStore.Current.StartupSoundFile);
            SettingsStore.Current.StartupSoundFile = string.Empty;
        }
        else
        {
            CustomizationService.Delete(SettingsStore.Current.ShutdownSoundFile);
            SettingsStore.Current.ShutdownSoundFile = string.Empty;
        }

        SettingsStore.Save();
        RefreshLook();
    }

    private void SetLookStatus(string message, bool warn)
    {
        LabIconStatus.Text = message;
        LabIconStatus.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    private void ApplyCustomizationToWindow()
        => (Window.GetWindow(this) as MainWindow)?.ApplyCustomization();

    /// <summary>离开设置页时把标题落盘（边打边存太吵）。</summary>
    private void CommitLook() => SettingsStore.Save();

    /// <summary>主页三块小组件的开关：显示时用强调色实心，隐藏时描边，文案里直接写清当前状态。</summary>
    private void RefreshWidgetToggles()
    {
        if (BtnWidgetCalendar is null) return;

        var widgets = SettingsStore.Current.HomeWidgets;

        Sync(BtnWidgetCalendar, Loc.T("日历"), widgets.Calendar);
        Sync(BtnWidgetWeather, Loc.T("天气"), widgets.Weather);
        Sync(BtnWidgetSites, Loc.T("常用网站"), widgets.Sites);

        static void Sync(OutlineButton button, string name, bool shown)
        {
            button.Content = $"{name}：{(shown ? Loc.T("显示") : Loc.T("隐藏"))}";
            button.Tone = shown ? ButtonTone.Solid : ButtonTone.Outline;
        }
    }

    /// <summary>切换某块主页小组件的显隐。改动立即落盘，回主页时按新设置重排。</summary>
    private void OnWidgetToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;

        var widgets = SettingsStore.Current.HomeWidgets;
        var shown = tag switch
        {
            "Calendar" => widgets.Calendar = !widgets.Calendar,
            "Weather" => widgets.Weather = !widgets.Weather,
            "Sites" => widgets.Sites = !widgets.Sites,
            _ => (bool?)null
        };
        if (shown is null) return;

        SettingsStore.Save();
        RefreshWidgetToggles();

        Log.Info(Loc.F("主页小组件「{0}」已改为{1}", tag, (shown.Value ? Loc.T("显示") : Loc.T("隐藏"))));
    }

    /// <summary>让主窗口按启用方案重排侧栏。</summary>
    private void ApplyLayoutToWindow()
        => (Window.GetWindow(this) as MainWindow)?.ApplyLayout();

    private void SetLayoutStatus(string message)
    {
        LabLayoutStatus.Text = message;
        LabLayoutStatus.SetResourceReference(TextBlock.ForegroundProperty, "Text.Tertiary");
    }

    // ————— 开机自启 —————

    /// <summary>
    /// 刷新开关。<paramref name="operation"/> 不为空表示刚点过开关，直接报这次的结果；否则按注册表实际状态描述。
    /// 状态一律以注册表为准，配置文件里的 AutoStart 字段只作记录。
    /// </summary>
    private void RefreshAutoStart(AutoStartResult? operation = null)
    {
        if (BtnAutoStart is null) return;

        var state = AutoStartManager.Query();

        BtnAutoStart.Content = state.IsEnabled ? Loc.T("已开启") : Loc.T("已关闭");
        BtnAutoStart.Tone = state.IsEnabled ? ButtonTone.Solid : ButtonTone.Outline;

        if (operation is not null)
        {
            SetAutoStartStatus(operation.Message, warn: !operation.Ok);
            return;
        }

        switch (state.Status)
        {
            case AutoStartStatus.Enabled:
                SetAutoStartStatus(Loc.F("自启命令：{0}", state.Command), warn: false);
                break;

            // 注册表里那条指向别的 exe（程序被挪过）：开关先按「关」显示，再点一次就改成当前位置
            case AutoStartStatus.PointsToOtherExe:
                SetAutoStartStatus(Loc.F("{0}再点一次开关即可改成当前位置。", state.Message), warn: true);
                break;

            case AutoStartStatus.Failed:
                SetAutoStartStatus(state.Message, warn: true);
                break;

            default:
                SetAutoStartStatus(Loc.T("未设置开机自启。"), warn: false);
                break;
        }
    }

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        var state = AutoStartManager.Query();

        // 注册表都读不出来时先别瞎改，把原因摆给用户看
        if (state.Status == AutoStartStatus.Failed)
        {
            SetAutoStartStatus(state.Message, warn: true);
            return;
        }

        var enable = !state.IsEnabled;
        var result = enable ? AutoStartManager.Enable() : AutoStartManager.Disable();

        if (result.Ok)
        {
            // 改注册表成功才同步配置字段，两边保持一致
            MultiplayerSettingsStore.Update(settings => settings.AutoStart = enable);
        }
        else
        {
            Log.Warn(Loc.F("开机自启设置失败：{0}", result.Message));
        }

        RefreshAutoStart(result);
    }

    private void SetAutoStartStatus(string message, bool warn)
    {
        LabAutoStartStatus.Text = message;
        LabAutoStartStatus.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 扩展模块 —————

    /// <summary>本进程内是否已经弹过「扩展是纯声明式」的首次提示。弹过就不再打扰。</summary>
    private static bool _extensionNoticeShown;

    /// <summary>重新读一遍扩展目录，再刷新列表。纯读文件，不执行任何扩展内容。</summary>
    private void RefreshExtensions()
    {
        if (ListExtensions is null) return;

        ExtensionStore.Reload();

        var all = ExtensionStore.All;

        ListExtensions.ItemsSource = all.Select(info => new ExtensionRow(info)).ToList();

        ScrollExtensions.Visibility = all.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        PanExtensionsEmpty.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        RefreshExtensionNetworkButton();

        if (all.Count == 0)
        {
            SetExtensionsHint(string.Empty, warn: false);
            return;
        }

        var failed = all.Count(info => info.Status == ExtensionStatus.Failed);

        SetExtensionsHint(
            Loc.F("共 {0} 个扩展：已启用 {1}，", all.Count, all.Count(info => info.Status == ExtensionStatus.Enabled)) +
            Loc.F("已停用 {0}，加载失败 {1}。", all.Count(info => info.Status == ExtensionStatus.Disabled), failed) +
            Loc.T("启用 / 停用会立即写回清单文件。"),
            warn: failed > 0);
    }

    /// <summary>数据源联网总开关的按钮文案。</summary>
    private void RefreshExtensionNetworkButton()
    {
        if (BtnExtensionNetwork is null) return;

        var allowed = SettingsStore.Current.AllowExtensionNetwork;

        BtnExtensionNetwork.Content = allowed ? Loc.T("联网：开") : Loc.T("联网：关");
        BtnExtensionNetwork.Tone = allowed ? ButtonTone.Solid : ButtonTone.Outline;
    }

    private void OnToggleExtensionNetworkClick(object sender, RoutedEventArgs e)
    {
        var allowed = !SettingsStore.Current.AllowExtensionNetwork;

        SettingsStore.Current.AllowExtensionNetwork = allowed;
        SettingsStore.Save();

        RefreshExtensionNetworkButton();
        SetExtensionsHint(allowed
            ? Loc.T("已允许扩展读取数据源（只读 http/https GET，带超时与内存缓存）。")
            : Loc.T("已关闭扩展联网：扩展只显示清单里写死的静态内容。"), warn: false);

        Log.Info(Loc.F("扩展数据源联网总开关已{0}", (allowed ? Loc.T("打开") : Loc.T("关闭"))));
    }

    private void OnReloadExtensionsClick(object sender, RoutedEventArgs e)
    {
        SetExtensionsHint(Loc.T("正在重新读取扩展目录…"), warn: false);

        RefreshExtensions();

        Log.Info(Loc.T("界面：已重新加载扩展目录"));
    }

    private void OnOpenExtensionsFolderClick(object sender, RoutedEventArgs e)
    {
        if (!ExtensionStore.OpenFolder()) SetExtensionsHint(Loc.T("扩展目录不存在或无法打开。"), warn: true);
    }

    /// <summary>新建：先问一个扩展名（= 清单文件名），再用表单建内容。</summary>
    private void OnNewExtensionClick(object sender, RoutedEventArgs e)
    {
        var id = TextInputWindow.Ask(Window.GetWindow(this), Loc.T("新建扩展"), Loc.T("给这个扩展起一个名字"),
            Loc.T("我的小组件"), Loc.T("会保存成「扩展目录\\<名字>.json」，只允许普通文件名（不能带路径分隔符）。"),
            name => ExtensionValidator.ValidateId(name));

        if (string.IsNullOrWhiteSpace(id)) return;

        if (ExtensionStore.Find(id) is not null)
        {
            SetExtensionsHint(Loc.F("已经有一个叫「{0}」的扩展了，换一个名字或直接编辑它。", id), warn: true);
            return;
        }

        OpenExtensionEditor(id, new ExtensionManifest());
    }

    /// <summary>编辑：把清单读出来回填到表单里。</summary>
    private void OnEditExtensionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ExtensionRow row }) return;

        if (!ExtensionStore.TryRead(row.Id, out var manifest, out var error))
        {
            SetExtensionsHint(Loc.F("打不开「{0}」的清单：{1}", row.Name, error), warn: true);
            return;
        }

        OpenExtensionEditor(row.Id, manifest);
    }

    /// <summary>打开表单窗口；窗口里保存成功（返回 true）后刷新列表。</summary>
    private void OpenExtensionEditor(string id, ExtensionManifest manifest)
    {
        var window = new ExtensionEditorWindow(id, manifest) { Owner = Window.GetWindow(this) };

        var saved = window.ShowDialog() == true;

        RefreshExtensions();

        if (saved) SetExtensionsHint(Loc.F("已保存「{0}」，回主页就能看到它的卡片。", id), warn: false);
    }

    /// <summary>启用 / 停用：改清单里的 enabled 字段并落盘。</summary>
    private void OnToggleExtensionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ExtensionRow row }) return;

        var enable = !row.IsEnabled;

        if (!ExtensionStore.TrySetEnabled(row.Id, enable, out var error))
        {
            SetExtensionsHint(Loc.F("操作失败：{0}", error), warn: true);
            return;
        }

        RefreshExtensions();

        SetExtensionsHint(enable
            ? Loc.F("已启用「{0}」，主页上会出现它的卡片。", row.Name)
            : Loc.F("已停用「{0}」，主页上它的卡片会消失。", row.Name), warn: false);
    }

    private void OnDeleteExtensionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ExtensionRow row }) return;

        var choice = ChoiceWindow.Ask(Window.GetWindow(this), Loc.T("删除扩展"),
            Loc.F("要删除扩展「{0}」吗？", row.Name),
            Loc.F("只会删掉扩展目录里的那份清单文件（{0}.json），不会动你电脑上的其它文件。", row.Id),
            new ChoiceOption(Loc.T("删除"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "delete") return;

        if (!ExtensionStore.TryDelete(row.Id, out var error))
        {
            SetExtensionsHint(Loc.F("删除失败：{0}", error), warn: true);
            return;
        }

        RefreshExtensions();
        SetExtensionsHint(Loc.F("已删除「{0}」。", row.Name), warn: false);
    }

    /// <summary>
    /// 首次进入设置页时弹一次安全说明：讲清扩展是纯声明式配置 —— 不执行代码、不读写电脑上的文件、
    /// 不改动系统，数据源只做 http/https 的只读 GET。确认过一次就不再弹。
    /// </summary>
    private void ShowExtensionNoticeOnce()
    {
        if (_extensionNoticeShown || SettingsStore.Current.ExtensionsNoticeShown) return;

        _extensionNoticeShown = true;

        ChoiceWindow.Ask(Window.GetWindow(this), Loc.T("扩展模块说明"), Loc.T("扩展是纯声明式配置，不会执行任何代码"),
            Loc.T("本启动器的扩展只是一份 JSON 清单：标题、图标、文字行，可选一个只读数据源与一个点击网址。\n\n") +
            Loc.T("· 启动器不会加载任何程序集、不会运行脚本，也没有任何执行用户代码的入口；\n") +
            Loc.T("· 扩展目录只被读取：启动器不会为扩展写缓存文件、不会写注册表、不会改动系统；\n") +
            Loc.T("· 数据源只做 http/https 的只读 GET，带超时与内存缓存，还可以在下面一键关掉；\n") +
            Loc.T("· 唯一会被写入的文件，就是你在这里新建 / 编辑的那份扩展清单本身。"),
            new ChoiceOption(Loc.T("我知道了"), "ok", ButtonTone.Solid));

        SettingsStore.Current.ExtensionsNoticeShown = true;
        SettingsStore.Save();
    }

    private void SetExtensionsHint(string message, bool warn)
    {
        LabExtensionsHint.Text = message;
        LabExtensionsHint.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Status.Warn" : "Text.Tertiary");
    }

    // ————— 数据目录 —————

    private void OnOpenDataFolderClick(object sender, MouseButtonEventArgs e)
        => ShellHelper.OpenFolder(Paths.Data);

    // ————— 配置备份与恢复 —————

    private void OnExportConfigClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("导出配置"),
            FileName = ConfigBackupService.SuggestedFileName,
            Filter = Loc.T("配置备份 (*.zip)|*.zip")
        };

        var owner = Window.GetWindow(this);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return;

        try
        {
            var instances = ConfigBackupService.Export(dialog.FileName);

            Log.Info(Loc.F("已导出配置（{0} 个实例）到 {1}", instances, dialog.FileName));

            ChoiceWindow.Info(owner, Loc.T("导出配置"),
                Loc.F("配置已导出：\n{0}\n\n包含设置、联机配置与 {1} 个实例的清单。", dialog.FileName, instances));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导出配置失败：{0}", ex.Message), ex);
            ChoiceWindow.Error(owner, Loc.T("导出配置"), Loc.F("导出配置失败：{0}", ex.Message));
        }
    }

    private void OnImportConfigClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);

        if (GameSessionHub.IsRunning)
        {
            ChoiceWindow.Warn(owner, Loc.T("导入配置"), Loc.T("请先停止游戏，再导入配置。"));
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = Loc.T("导入配置"),
            Filter = Loc.T("配置备份 (*.zip)|*.zip"),
            CheckFileExists = true
        };

        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return;

        var confirmed = ChoiceWindow.Confirm(owner, Loc.T("导入配置"),
            Loc.T("导入会覆盖当前的设置与联机配置，实例按 Id 合并（同名覆盖、其余保留）。"),
            Loc.T("导入前会自动把当前配置备份到数据目录的 backup 文件夹。\n\n确定继续？"),
            confirmText: Loc.T("导入"));

        if (!confirmed) return;

        var result = ConfigBackupService.Import(dialog.FileName);

        if (!result.Success)
        {
            ChoiceWindow.Error(owner, Loc.T("导入配置"), result.Message);
            return;
        }

        Log.Info(Loc.F("已导入配置：{0}，来自 {1}", result.Message, dialog.FileName));

        ChoiceWindow.Info(owner, Loc.T("导入配置"),
            result.Message + "\n\n" + Loc.T("重启启动器后，所有设置与实例才会完整生效。"));

        // 设置与实例都已从磁盘重新读取，界面上的语言 / 主题等需要重建页面才能跟上
        App.RestartForReload();
    }
}
