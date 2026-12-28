using System.IO;
using System.Windows;
using System.Windows.Controls;
using HMOL.App.Animation;
using HMOL.App.Controls;
using HMOL.App.Controls.Svg;
using HMOL.App.Windows;
using HMOL.Core.App;
using HMOL.Core.Backup;
using HMOL.Core.Diagnostics;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.Launch;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using HMOL.Core.Packages;
using HMOL.Core.Updater;
using Microsoft.Win32;

namespace HMOL.App.Pages;

/// <summary>工具页里游玩统计的一行。</summary>
public sealed class InstanceStatRow
{
    public required string Name { get; init; }

    public required string Detail { get; init; }
}

/// <summary>启动前检查结果的一行。</summary>
public sealed class CheckRow
{
    public required string Title { get; init; }

    public required string Detail { get; init; }

    public bool IsBlocking { get; init; }

    public bool IsWarning { get; init; }
}

/// <summary>游戏体检卡片里「体检对象」下拉框的一项。</summary>
public sealed class HealthTargetOption
{
    public required GameInstance Instance { get; init; }

    public string Display => $"{Instance.Name} · {GameKinds.DisplayName(Instance.Kind)}";
}

/// <summary>游戏体检结果的一行。</summary>
public sealed class HealthRow
{
    public required string Title { get; init; }

    public required string Detail { get; init; }

    public bool IsWarning { get; init; }

    public bool IsBlocking { get; init; }

    public bool IsInfo { get; init; }

    public bool CanFix => Fix != HealthFixKind.None;

    public string FixLabel { get; init; } = string.Empty;

    public required GameInstance Instance { get; init; }

    public HealthFixKind Fix { get; init; }

    public int FixWidth { get; init; }

    public int FixHeight { get; init; }
}

/// <summary>实例管理 → 工具与清理：游戏体检与修复、游玩统计、启动前检查、启动选项与安全清理。</summary>
public partial class PageInstanceTools : LauncherPage
{
    private readonly PageAnimator _anim = new("insttool:");
    private bool _subscribed;
    private bool _checking;
    private bool _envChecking;
    private bool _healthChecking;
    private bool _healthAllMode;
    private string _healthReportText = string.Empty;

    public PageInstanceTools()
    {
        InitializeComponent();
        _anim.Group(0, HeaderTools);
        _anim.Group(40, CardStats, CardHealth, CardCheck, CardEnv, CardClean);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        RefreshStats();
        UpdateCheckTarget();
        RefreshHealthTargets();
    }

    public override bool HandlesEnterAnimation => true;

    public override void OnEnter()
    {
        RefreshStats();
        UpdateCheckTarget();
        RefreshHealthTargets();
        _anim.Play();
    }

    public override void OnLeave() => _anim.Stop();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed) return;

        _subscribed = true;
        InstanceStore.Changed += OnStoreChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed) return;

        _subscribed = false;
        InstanceStore.Changed -= OnStoreChanged;
    }

    private void OnStoreChanged()
    {
        if (Dispatcher.CheckAccess())
        {
            RefreshStats();
            UpdateCheckTarget();
            RefreshHealthTargets();
        }
        else
        {
            Dispatcher.InvokeAsync(() =>
            {
                RefreshStats();
                UpdateCheckTarget();
                RefreshHealthTargets();
            });
        }
    }

    // ————— 游玩统计 —————

    private void RefreshStats()
    {
        if (PanStats is null) return;

        var rows = InstanceManager.All
            .OrderByDescending(instance => instance.LastLaunchedAt ?? DateTime.MinValue)
            .ThenBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
            .Select(instance => new InstanceStatRow
            {
                Name = instance.Name,
                Detail = FormatStats(instance)
            })
            .ToList();

        PanStats.ItemsSource = rows;
        PanStats.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        LabStatsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatStats(GameInstance instance)
    {
        if (instance.PlayCount <= 0) return Loc.T("还没有启动过");

        var seconds = Math.Max(0, instance.PlaySeconds);
        var duration = seconds >= 3600
            ? Loc.F("{0} 小时 {1} 分钟", seconds / 3600, seconds % 3600 / 60)
            : seconds >= 60
                ? Loc.F("{0} 分钟", seconds / 60)
                : Loc.T("不足 1 分钟");

        var last = instance.LastLaunchedAt is null
            ? Loc.T("时间未知")
            : instance.LastLaunchedAt.Value.ToString("yyyy-MM-dd HH:mm");

        return Loc.F("已启动 {0} 次 · 累计游玩 {1} · 最近启动：{2}", instance.PlayCount, duration, last);
    }

    // ————— 游戏体检与修复 —————

    private void RefreshHealthTargets()
    {
        if (CmbHealthInstance is null) return;

        var previousId = (CmbHealthInstance.SelectedItem as HealthTargetOption)?.Instance.Id;
        var options = InstanceManager.All.Select(instance => new HealthTargetOption { Instance = instance }).ToList();

        CmbHealthInstance.ItemsSource = options;
        CmbHealthInstance.SelectedItem =
            options.FirstOrDefault(option => string.Equals(option.Instance.Id, previousId, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault(option => ReferenceEquals(option.Instance, InstanceManager.Current))
            ?? options.FirstOrDefault();

        var hasInstances = options.Count > 0;
        BtnRunHealth.IsEnabled = hasInstances && !_healthChecking;
        BtnRunAllHealth.IsEnabled = hasInstances && !_healthChecking;
    }

    /// <summary>修正分辨率时推荐的屏幕分辨率：取主显示器并确保为偶数。</summary>
    private static (int Width, int Height) RecommendedResolution()
    {
        var width = (int)Math.Round(SystemParameters.PrimaryScreenWidth);
        var height = (int)Math.Round(SystemParameters.PrimaryScreenHeight);

        width = Math.Clamp(width, 800, 7680);
        height = Math.Clamp(height, 600, 4320);

        if (width % 2 != 0) width++;
        if (height % 2 != 0) height++;

        return (width, height);
    }

    private void OnRunHealthClick(object sender, RoutedEventArgs e)
    {
        if (_healthChecking || CmbHealthInstance?.SelectedItem is not HealthTargetOption option) return;

        _ = RunHealthAsync([option.Instance], allMode: false);
    }

    private void OnRunAllHealthClick(object sender, RoutedEventArgs e)
    {
        if (_healthChecking) return;

        var instances = InstanceManager.All.ToList();
        if (instances.Count == 0) return;

        _ = RunHealthAsync(instances, allMode: true);
    }

    /// <summary>供实例卡片跳转：选中指定实例并立即做一次完整体检。</summary>
    public void RunHealthFor(GameInstance instance)
    {
        if (instance is null) return;

        var fresh = InstanceManager.All.FirstOrDefault(item => item.Id == instance.Id) ?? instance;

        RefreshHealthTargets();

        if (CmbHealthInstance?.ItemsSource is IEnumerable<HealthTargetOption> options)
        {
            var target = options.FirstOrDefault(option => option.Instance.Id == fresh.Id)
                         ?? options.FirstOrDefault(option =>
                             string.Equals(option.Instance.Name, fresh.Name, StringComparison.OrdinalIgnoreCase));

            if (target is not null) CmbHealthInstance.SelectedItem = target;
        }

        _ = RunHealthAsync([fresh], allMode: false);
    }

    private async Task RunHealthAsync(IReadOnlyList<GameInstance> instances, bool allMode)
    {
        if (_healthChecking || instances.Count == 0) return;

        _healthChecking = true;
        _healthAllMode = allMode;
        BtnRunHealth.IsEnabled = false;
        BtnRunAllHealth.IsEnabled = false;
        LabHealthSummary.Text = Loc.T("正在体检…");
        PanHealthResults.ItemsSource = null;

        var (width, height) = RecommendedResolution();
        IReadOnlyList<GameHealthReport> reports;

        try
        {
            reports = await Task.Run(() => instances.Select(instance => GameHealthService.Check(instance, width, height)).ToList());
        }
        catch (Exception ex)
        {
            _healthChecking = false;
            RefreshHealthTargets();
            LabHealthSummary.Text = Loc.F("体检失败：{0}", ex.Message);
            return;
        }

        _healthChecking = false;
        RefreshHealthTargets();
        RenderHealthReports(reports, allMode);
    }

    private void RenderHealthReports(IReadOnlyList<GameHealthReport> reports, bool allMode)
    {
        var rows = new List<HealthRow>();

        foreach (var report in reports)
        {
            foreach (var item in report.Items)
            {
                rows.Add(new HealthRow
                {
                    Title = allMode ? Loc.F("{0} · {1}", report.Instance.Name, item.Title) : item.Title,
                    Detail = item.Detail,
                    IsWarning = item.Level == HealthLevel.Warn,
                    IsBlocking = item.Level == HealthLevel.Fail,
                    IsInfo = item.Level == HealthLevel.Info,
                    Instance = report.Instance,
                    Fix = item.Fix,
                    FixLabel = item.FixLabel,
                    FixWidth = item.FixWidth,
                    FixHeight = item.FixHeight
                });
            }
        }

        PanHealthResults.ItemsSource = rows;
        _healthReportText = string.Join(Environment.NewLine + Environment.NewLine, reports.Select(report => report.ToText()));
        BtnCopyHealthReport.IsEnabled = _healthReportText.Length > 0;
        BtnExportHealthReport.IsEnabled = _healthReportText.Length > 0;

        if (!allMode && reports.Count == 1)
        {
            var report = reports[0];
            var version = report.VersionText.Length > 0 ? Loc.F("（{0}）", report.VersionText) : string.Empty;

            LabHealthSummary.Text = Loc.F("「{0}」体检完成{1}：通过 {2} 项，提醒 {3} 项，异常 {4} 项。",
                report.Instance.Name, version, report.PassCount, report.WarnCount, report.FailCount);
        }
        else
        {
            var clean = reports.Count(report => !report.HasIssues);
            var warned = reports.Count(report => report.WarnCount > 0 && report.FailCount == 0);
            var failed = reports.Count(report => report.FailCount > 0);

            LabHealthSummary.Text = Loc.F("共体检 {0} 个实例：{1} 个完全正常，{2} 个有提醒，{3} 个有异常。",
                reports.Count, clean, warned, failed);
        }
    }

    private async void OnFixHealthClick(object sender, RoutedEventArgs e)
    {
        if (_healthChecking) return;
        if (sender is not FrameworkElement { Tag: HealthRow row }) return;

        var fix = row.Fix;
        if (fix == HealthFixKind.None) return;

        var owner = Window.GetWindow(this);
        var instance = row.Instance;
        string title;
        string message;
        string detail;

        switch (fix)
        {
            case HealthFixKind.ResetKind:
                title = Loc.T("修正游戏类型");
                message = Loc.F("把实例「{0}」的游戏类型改为目录匹配的类型？", instance.Name);
                detail = Loc.T("只修改实例配置，不会改动游戏文件。");
                break;
            case HealthFixKind.ResetExecutable:
                title = Loc.T("恢复自动探测主程序");
                message = Loc.F("清除实例「{0}」里已失效的主程序设置？", instance.Name);
                detail = Loc.T("清除后会按游戏类型自动探测目录里的主程序。");
                break;
            case HealthFixKind.SyncIsolation:
                title = Loc.T("补齐隔离目录");
                message = Loc.F("从游戏本体为「{0}」补齐隔离目录里缺失的文件？", instance.Name);
                detail = Loc.T("只补不删，不会改动原始游戏目录；大体积资源用硬链接共享。");
                break;
            case HealthFixKind.ReapplyLayers:
                title = Loc.T("重新应用已启用包");
                message = Loc.F("重新应用实例「{0}」当前已启用的包？", instance.Name);
                detail = Loc.T("会逐个禁用再启用已启用的包，让隔离目录里缺失或被改坏的文件按包源恢复；需要一点时间。");
                break;
            case HealthFixKind.FixGameIni:
                title = Loc.T("修正游戏分辨率");
                message = Loc.F("把游戏配置里的分辨率改为 {0}×{1}？", row.FixWidth, row.FixHeight);
                detail = Loc.T("会修改游戏目录里的 ini 文件，并先把原文件备份成 .bak-时间戳；如遇异常可用备份还原。");
                break;
            case HealthFixKind.RelocateDirectory:
                RelocateInstance(instance);
                return;
            default:
                return;
        }

        if (!ChoiceWindow.Confirm(owner, title, message, detail)) return;

        _healthChecking = true;
        BtnRunHealth.IsEnabled = false;
        BtnRunAllHealth.IsEnabled = false;

        InstanceResult result;

        try
        {
            if (fix is HealthFixKind.SyncIsolation or HealthFixKind.ReapplyLayers)
            {
                var progress = ProgressWindow.Open(owner, title, Loc.T("正在修复…"), indeterminate: true, canCancel: false);

                try
                {
                    result = await Task.Run(() => GameHealthService.ApplyFix(instance, fix, row.FixWidth, row.FixHeight));
                }
                finally
                {
                    progress.Finish();
                }
            }
            else
            {
                result = await Task.Run(() => GameHealthService.ApplyFix(instance, fix, row.FixWidth, row.FixHeight));
            }
        }
        catch (Exception ex)
        {
            _healthChecking = false;
            RefreshHealthTargets();
            ShowNotice(Loc.F("修复失败：{0}", ex.Message), true);
            return;
        }

        _healthChecking = false;
        ShowNotice(result.Message, !result.Success);
        if (!result.Success) Notify(result.Message, title, MessageBoxImage.Warning);

        var targets = _healthAllMode
            ? InstanceManager.All.ToList()
            : InstanceManager.All.Where(item => item.Id == instance.Id).ToList();

        if (targets.Count > 0) await RunHealthAsync(targets, _healthAllMode);
        else RefreshHealthTargets();
    }

    /// <summary>目录失效时让用户重新选择游戏目录并写回实例配置，随后重新体检。</summary>
    private async void RelocateInstance(GameInstance instance)
    {
        var owner = Window.GetWindow(this);
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("选择新的游戏目录"),
            Multiselect = false
        };

        if (dialog.ShowDialog(owner) != true) return;

        var folder = GameLocator.NormalizePath(dialog.FolderName);

        _healthChecking = true;
        BtnRunHealth.IsEnabled = false;
        BtnRunAllHealth.IsEnabled = false;

        InstanceResult result;

        try
        {
            result = await Task.Run(() => InstanceManager.Update(instance.Id, newPath: folder));
        }
        catch (Exception ex)
        {
            _healthChecking = false;
            RefreshHealthTargets();
            ShowNotice(Loc.F("重新定位失败：{0}", ex.Message), true);
            return;
        }

        _healthChecking = false;
        ShowNotice(result.Message, !result.Success);
        if (!result.Success) Notify(result.Message, Loc.T("重新定位目录"), MessageBoxImage.Warning);

        var targets = _healthAllMode
            ? InstanceManager.All.ToList()
            : InstanceManager.All.Where(item => item.Id == instance.Id).ToList();

        if (targets.Count > 0) await RunHealthAsync(targets, _healthAllMode);
        else RefreshHealthTargets();
    }

    private void OnCopyHealthReportClick(object sender, RoutedEventArgs e)
    {
        if (_healthReportText.Length == 0) return;

        try
        {
            Clipboard.SetText(_healthReportText);
            ShowNotice(Loc.T("体检报告已复制到剪贴板。"), false);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("复制体检报告失败：{0}", ex.Message));
            ShowNotice(Loc.F("复制失败：{0}", ex.Message), true);
        }
    }

    private void OnExportHealthReportClick(object sender, RoutedEventArgs e)
    {
        if (_healthReportText.Length == 0) return;

        var owner = Window.GetWindow(this);
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("导出体检报告"),
            FileName = $"HMOL_health_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            DefaultExt = ".txt",
            Filter = Loc.T("文本文件 (*.txt)|*.txt")
        };

        if (dialog.ShowDialog(owner) != true) return;

        try
        {
            File.WriteAllText(dialog.FileName, _healthReportText, new System.Text.UTF8Encoding(true));
            ShowNotice(Loc.F("体检报告已导出：{0}", dialog.FileName), false);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导出体检报告失败：{0}", dialog.FileName), ex);
            ShowNotice(Loc.F("导出失败：{0}", ex.Message), true);
        }
    }

    // ————— 启动前检查 / 启动选项 —————

    private void UpdateCheckTarget()
    {
        if (LabCheckTarget is null) return;

        var instance = InstanceManager.Current;
        var ready = instance is not null;

        LabCheckTarget.Text = ready
            ? Loc.F("检查对象 = 当前实例「{0}」\n{1}", instance!.Name, instance.EffectiveGameDir)
            : Loc.T("还没有当前实例：请先在「实例列表」里把某个实例设为当前实例。");

        BtnRunCheck.IsEnabled = ready && !_checking;
        BtnLaunchOptions.IsEnabled = ready;
    }

    private async void OnRunCheckClick(object sender, RoutedEventArgs e)
    {
        if (_checking) return;

        var instance = InstanceManager.Current;
        if (instance is null) return;

        _checking = true;
        BtnRunCheck.IsEnabled = false;
        LabCheckSummary.Text = Loc.T("正在检查…");
        PanCheckResults.ItemsSource = null;

        LaunchCheckResult result;

        try
        {
            result = await Task.Run(() => LaunchPreCheckService.Check(instance, instance.Executable));
        }
        catch (Exception ex)
        {
            _checking = false;
            UpdateCheckTarget();
            LabCheckSummary.Text = Loc.F("检查失败：{0}", ex.Message);
            return;
        }

        _checking = false;
        UpdateCheckTarget();

        if (!result.HasIssues)
        {
            LabCheckSummary.Text = Loc.T("检查通过，没有发现问题。");
            PanCheckResults.ItemsSource = null;
            return;
        }

        var blocking = result.Items.Count(item => item.Blocking);
        var warnings = result.Items.Count - blocking;

        LabCheckSummary.Text = Loc.F("共发现 {0} 项：{1} 项会阻止启动，{2} 项提醒。", result.Items.Count, blocking, warnings);
        PanCheckResults.ItemsSource = result.Items.Select(item => new CheckRow
        {
            Title = item.Title,
            Detail = item.Detail,
            IsBlocking = item.Blocking,
            IsWarning = !item.Blocking
        }).ToList();
    }

    private void OnLaunchOptionsClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        var dialog = new LaunchOptionsWindow(instance) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;

        ShowNotice(Loc.F("实例「{0}」的启动选项已更新。", instance.Name), false);
        UpdateCheckTarget();
    }

    // ————— 环境自检 —————

    private async void OnRunEnvCheckClick(object sender, RoutedEventArgs e)
    {
        if (_envChecking) return;

        _envChecking = true;
        BtnRunEnvCheck.IsEnabled = false;
        LabEnvSummary.Text = Loc.T("正在自检…");
        PanEnvResults.ItemsSource = null;

        IReadOnlyList<EnvCheckItem> items;
        try
        {
            items = await Task.Run(() => EnvironmentCheckService.Run());
        }
        catch (Exception ex)
        {
            _envChecking = false;
            BtnRunEnvCheck.IsEnabled = true;
            LabEnvSummary.Text = Loc.F("自检失败：{0}", ex.Message);
            return;
        }

        _envChecking = false;
        BtnRunEnvCheck.IsEnabled = true;

        var passed = items.Count(item => item.Level == EnvCheckLevel.Pass);
        var warnings = items.Count(item => item.Level == EnvCheckLevel.Warn);
        var failed = items.Count(item => item.Level == EnvCheckLevel.Fail);

        LabEnvSummary.Text = Loc.F("共 {0} 项：通过 {1} 项，提醒 {2} 项，异常 {3} 项。", items.Count, passed, warnings, failed);
        PanEnvResults.ItemsSource = items.Select(item => new CheckRow
        {
            Title = item.Title,
            Detail = item.Detail,
            IsBlocking = item.Level == EnvCheckLevel.Fail,
            IsWarning = item.Level == EnvCheckLevel.Warn
        }).ToList();
    }

    // ————— 清理工具 —————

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
        ShowNotice(removed > 0 ? Loc.F("已清理 {0} 份旧日志。", removed) : Loc.T("没有需要清理的旧日志。"), false);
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

        try
        {
            var result = await Task.Run(() =>
            {
                var count = CleanDirectory(Paths.Temp, out var size);
                count += CleanDirectory(Paths.Cache, out var cacheSize);
                return (count, size + cacheSize);
            });

            progress.Finish();
            ShowNotice(Loc.F("已清理 {0} 个临时文件，释放 {1}。", result.Item1, BackupService.FormatSize(result.Item2)), false);
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Warn(Loc.F("清理临时文件失败：{0}", ex.Message));
            ShowNotice(Loc.F("清理失败：{0}", ex.Message), true);
        }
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

            progress.Finish();
            ShowNotice(result.Item1 > 0
                ? Loc.F("已清理 {0} 个无用对象文件，释放 {1}。", result.Item1, BackupService.FormatSize(result.Item2))
                : Loc.T("没有发现无用的对象库文件。"), false);
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Warn(Loc.F("清理对象库失败：{0}", ex.Message));
            ShowNotice(Loc.F("清理失败：{0}", ex.Message), true);
        }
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
        ShowNotice(Loc.T("已清理旧更新残留（保留最近一份回滚备份）。"), false);
    }

    private async void OnExportDiagnosticClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dialog = new SaveFileDialog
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
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("导出诊断包失败"), ex);
            ShowNotice(Loc.F("导出诊断包失败：{0}", ex.Message), true);
        }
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

    private void OnDismissNoticeClick(object sender, RoutedEventArgs e) => BarNotice.Visibility = Visibility.Collapsed;

    private void ShowNotice(string text, bool isError)
    {
        if (BarNotice is null) return;

        LabNotice.Text = text;
        BarNotice.Visibility = Visibility.Visible;

        BarNotice.SetResourceReference(BackgroundProperty, isError ? "Status.DangerSoft" : "Accent.Faint");
        IconNotice.Icon = isError ? "lucide/triangle-alert" : "lucide/info";
        IconNotice.SetResourceReference(SvgIcon.IconBrushProperty, isError ? "Status.Danger" : "Accent.Base");
    }

    private void Notify(string message, string title, MessageBoxImage icon)
    {
        var owner = Window.GetWindow(this);

        switch (icon)
        {
            case MessageBoxImage.Error:
                ChoiceWindow.Error(owner, title, message);
                break;
            case MessageBoxImage.Warning:
                ChoiceWindow.Warn(owner, title, message);
                break;
            default:
                ChoiceWindow.Info(owner, title, message);
                break;
        }
    }
}
