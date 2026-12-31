using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HMOL.App.Animation;
using HMOL.App.Controls;
using HMOL.App.Controls.Svg;
using HMOL.App.Services;
using HMOL.App.Windows;
using HMOL.Core.App;
using HMOL.Core.Backup;
using HMOL.Core.Diagnostics;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Logging;
using Microsoft.Win32;
using HMOL.Core.Localization;

namespace HMOL.App.Pages;

/// <summary>实例卡片的数据。体积要后台算，所以只有它带变更通知。</summary>
public sealed class InstanceCardItem : INotifyPropertyChanged
{
    private string _sizeText = Loc.T("占用体积：—");

    public InstanceCardItem(GameInstance instance)
    {
        Instance = instance;
        IconImage = GameIconProvider.Resolve(instance);
        QuickHealth = GameHealthService.QuickCheck(instance);
    }

    public GameInstance Instance { get; }

    /// <summary>快速体检结果（卡片上的健康标识，点击可跳到体检页做完整检查）。</summary>
    public HealthLevel QuickHealth { get; }

    public string HealthLabel => QuickHealth switch
    {
        HealthLevel.Fail => Loc.T("体检异常"),
        HealthLevel.Warn => Loc.T("体检提醒"),
        _ => Loc.T("体检")
    };

    public ButtonTone HealthTone => QuickHealth switch
    {
        HealthLevel.Fail => ButtonTone.Danger,
        HealthLevel.Warn => ButtonTone.Outline,
        _ => ButtonTone.Plain
    };

    /// <summary>卡片图标：按游戏类型取（心灵终结 / 原版 / 尤复 / 其它 Mod 的主程序图标）。</summary>
    public ImageSource? IconImage { get; }

    /// <summary>取到游戏图标时显示图片，否则退回矢量图标。</summary>
    public bool HasIconImage => IconImage is not null;

    public bool HasFallbackIcon => IconImage is null;

    public string Name => Instance.Name;

    public string GameDir => Instance.IsolationEnabled
        ? Loc.F("{0}（隔离：{1}）", Instance.GameDir, Instance.EffectiveGameDir)
        : Instance.GameDir;

    public string GameDirToolTip => Instance.IsolationEnabled
        ? Loc.F("原始游戏目录：{0}\n隔离运行目录：{1}", Instance.GameDir, Instance.EffectiveGameDir)
        : Instance.GameDir;

    public bool IsIsolated => Instance.IsolationEnabled;

    public string Summary => Instance.IsolationEnabled
        ? Loc.F("{0} · 版本隔离", Instance.Summary)
        : Instance.Summary;

    public string Note => Instance.Note;

    public bool HasNote => !string.IsNullOrWhiteSpace(Instance.Note);

    public bool Pinned => Instance.Pinned;

    public string TagSummary => Instance.TagsDisplay;

    public bool HasTags => Instance.Tags.Count > 0;

    /// <summary>实例是否被导出者锁定为强制开启反作弊（卡片上显示锁定标识）。</summary>
    public bool IsAntiCheatLocked => Instance.IsAntiCheatLocked;

    public bool IsValid => Instance.IsValid;

    public bool IsCurrent => ReferenceEquals(Instance, InstanceStore.Current);

    /// <summary>自定义排序模式下才显示左移 / 右移按钮。</summary>
    public Visibility MoveVisibility => string.Equals(SettingsStore.Current.InstanceSortMode, "manual", StringComparison.OrdinalIgnoreCase)
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string SizeText
    {
        get => _sizeText;
        set
        {
            _sizeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeText)));
        }
    }

    public string PlayStatsText
    {
        get
        {
            if (Instance.PlayCount <= 0) return Loc.T("还没有启动记录");

            var seconds = Math.Max(0, Instance.PlaySeconds);
            var duration = seconds >= 3600
                ? Loc.F("{0} 小时 {1} 分钟", seconds / 3600, seconds % 3600 / 60)
                : seconds >= 60
                    ? Loc.F("{0} 分钟", seconds / 60)
                    : Loc.T("不足 1 分钟");

            return Loc.F("已启动 {0} 次 · 累计游玩 {1}", Instance.PlayCount, duration);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 实例页（实例列表）：实例的增删改查、导入导出与启动。
/// 所有落盘动作都走 <see cref="InstanceManager"/>。
/// </summary>
public partial class PageInstances : LauncherPage
{
    /// <summary>本页动画：键统一带 <c>inst:</c> 前缀，离开页面时一次收干净。</summary>
    private readonly PageAnimator _anim = new("inst:");

    private List<InstanceCardItem> _items = [];

    private bool _subscribed;

    /// <summary>实例筛选关键词（空串表示不过滤），同时匹配实例名与游戏目录。</summary>
    private string _filter = string.Empty;

    /// <summary>填充排序下拉框时挡掉 SelectionChanged。</summary>
    private bool _suppressSortChanged = true;

    private sealed record InstanceSortOption(string Value, string Display);

    public PageInstances()
    {
        InitializeComponent();

        // 入场计划：页头 → 实例列表（或空态），组内 40ms 一档
        _anim.Group(0, HeaderInstances);
        _anim.Group(40, ScrollInstances, CardEmpty, CardNoMatch);

        BuildSortOptions();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        RefreshAll();
    }

    public override void OnEnter()
    {
        SyncSortSelection();
        RefreshAll();
        _anim.Play();
    }

    private void BuildSortOptions()
    {
        if (CmbSort is null) return;

        _suppressSortChanged = true;
        var options = new List<InstanceSortOption>
        {
            new("default", Loc.T("默认排序")),
            new("recent", Loc.T("最近启动")),
            new("name", Loc.T("名称")),
            new("manual", Loc.T("自定义"))
        };

        CmbSort.ItemsSource = options;
        CmbSort.SelectedItem = options.FirstOrDefault(item => string.Equals(item.Value, SettingsStore.Current.InstanceSortMode, StringComparison.OrdinalIgnoreCase))
                               ?? options[0];
        _suppressSortChanged = false;
    }

    private void SyncSortSelection()
    {
        if (CmbSort?.ItemsSource is not IEnumerable<InstanceSortOption> options) return;

        _suppressSortChanged = true;
        var current = SettingsStore.Current.InstanceSortMode;
        CmbSort.SelectedItem = options.FirstOrDefault(item => string.Equals(item.Value, current, StringComparison.OrdinalIgnoreCase));
        _suppressSortChanged = false;
    }

    private void OnSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSortChanged || CmbSort?.SelectedItem is not InstanceSortOption option) return;

        if (string.Equals(SettingsStore.Current.InstanceSortMode, option.Value, StringComparison.OrdinalIgnoreCase)) return;

        SettingsStore.Current.InstanceSortMode = option.Value;

        // 第一次切到自定义排序时，按当前默认顺序生成一份初始顺序
        if (string.Equals(option.Value, "manual", StringComparison.OrdinalIgnoreCase))
            SettingsStore.Current.InstanceManualOrder = EnsureManualOrder();

        SettingsStore.Save();
        RefreshInstances();
    }

    /// <summary>离开页面：把带 <c>inst:</c> 前缀的动画全部收干净。</summary>
    public override void OnLeave() => _anim.Stop();

    /// <summary>本页自己管入场动画（见 <see cref="PageAnimator"/>）。</summary>
    public override bool HandlesEnterAnimation => true;

    /// <summary>作为「实例管理」的子页时换上子页标题；独立「游戏实例」页保持默认标题。</summary>
    internal void SetEmbeddedHeader(string title, string subtitle)
    {
        HeaderInstances.Title = title;
        HeaderInstances.Subtitle = subtitle;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed) return;

        _subscribed = true;
        InstanceStore.Changed += OnStoreChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            _subscribed = false;
            InstanceStore.Changed -= OnStoreChanged;
        }

        _anim.Stop();
    }

    private void OnStoreChanged()
    {
        if (Dispatcher.CheckAccess()) RefreshAll();
        else Dispatcher.InvokeAsync(RefreshAll);
    }

    private void RefreshAll()
    {
        RefreshInstances();
    }

    // ————— 实例列表 —————
    private void RefreshInstances()
    {
        if (PanInstances is null) return;

        var instances = InstanceManager.All;
        var matched = SortInstances(instances.Where(Matches).ToList());

        _items = matched.Select(instance => new InstanceCardItem(instance)).ToList();
        PanInstances.ItemsSource = _items;

        var noInstance = instances.Count == 0;
        var noMatch = !noInstance && _items.Count == 0;

        PanInstances.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        CardEmpty.Visibility = noInstance ? Visibility.Visible : Visibility.Collapsed;

        // 「一个实例都没有」与「筛掉了」是两种空，提示不该混着用
        CardNoMatch.Visibility = noMatch ? Visibility.Visible : Visibility.Collapsed;
        if (noMatch) LabNoMatch.Text = Loc.F("没有名称或目录包含「{0}」的实例。", _filter);

        _ = RefreshSizesAsync();
    }

    /// <summary>按设置里的排序方式重排实例；默认排序把当前实例放在最前面。</summary>
    private static List<GameInstance> SortInstances(List<GameInstance> instances)
    {
        var mode = (SettingsStore.Current.InstanceSortMode ?? "default").Trim().ToLowerInvariant();

        return mode switch
        {
            "recent" => instances
                .OrderBy(item => item.Pinned ? 0 : 1)
                .ThenByDescending(item => item.LastLaunchedAt ?? DateTime.MinValue)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            "name" => instances
                .OrderBy(item => item.Pinned ? 0 : 1)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            "manual" => instances
                .OrderBy(item => item.Pinned ? 0 : 1)
                .ThenBy(item => ManualOrderIndex(item.Id))
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            _ => instances
                .OrderBy(item => item.Pinned ? 0 : 1)
                .ThenBy(item => ReferenceEquals(item, InstanceStore.Current) ? 0 : 1)
                .ToList()
        };
    }

    private static int ManualOrderIndex(string instanceId)
    {
        var order = SettingsStore.Current.InstanceManualOrder ?? [];
        var index = order.FindIndex(id => string.Equals(id, instanceId, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : int.MaxValue;
    }

    /// <summary>整理自定义排序清单：移除已删除的实例，新实例按默认顺序补到末尾。</summary>
    private static List<string> EnsureManualOrder()
    {
        var all = InstanceManager.All;
        var order = (SettingsStore.Current.InstanceManualOrder ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(id => all.Any(instance => string.Equals(instance.Id, id, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var missing = all
            .Where(instance => !order.Contains(instance.Id, StringComparer.OrdinalIgnoreCase))
            .OrderBy(instance => instance.Pinned ? 0 : 1)
            .ThenBy(instance => ReferenceEquals(instance, InstanceStore.Current) ? 0 : 1)
            .ThenBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
            .Select(instance => instance.Id);

        order.AddRange(missing);
        return order;
    }

    private void OnMoveLeftClick(object sender, RoutedEventArgs e) => MoveInstance(sender, -1);

    private void OnMoveRightClick(object sender, RoutedEventArgs e) => MoveInstance(sender, 1);

    private void MoveInstance(object sender, int direction)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var order = EnsureManualOrder();
        SettingsStore.Current.InstanceManualOrder = order;

        var ordered = SortInstances(InstanceManager.All.ToList());
        var index = ordered.FindIndex(item => item.Id == instance.Id);
        var targetIndex = index + direction;

        if (index < 0 || targetIndex < 0 || targetIndex >= ordered.Count) return;

        var neighbor = ordered[targetIndex];

        // 置顶与非置顶不允许互换，保持置顶实例始终排在前面
        if (neighbor.Pinned != instance.Pinned) return;

        var a = order.FindIndex(id => string.Equals(id, instance.Id, StringComparison.OrdinalIgnoreCase));
        var b = order.FindIndex(id => string.Equals(id, neighbor.Id, StringComparison.OrdinalIgnoreCase));
        if (a < 0 || b < 0) return;

        (order[a], order[b]) = (order[b], order[a]);
        SettingsStore.Current.InstanceManualOrder = order;
        SettingsStore.Save();
        RefreshInstances();
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        var text = TxtFilter.Text.Trim();

        if (string.Equals(text, _filter, StringComparison.Ordinal)) return;

        _filter = text;
        RefreshInstances();
    }

    private bool Matches(GameInstance instance)
        => _filter.Length == 0
           || instance.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase)
           || instance.GameDir.Contains(_filter, StringComparison.OrdinalIgnoreCase)
           || instance.EffectiveGameDir.Contains(_filter, StringComparison.OrdinalIgnoreCase)
           || instance.Tags.Any(tag => tag.Contains(_filter, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 实例体积：先用内存 / 落盘缓存秒显示，再在页面可见时后台静默刷新；
    /// 页面不可见时不做后台扫描，等真正打开实例列表再刷新。
    /// </summary>
    private async Task RefreshSizesAsync()
    {
        var items = _items;
        var pending = new List<InstanceCardItem>();

        foreach (var item in items)
        {
            // 隔离实例统计隔离目录，未隔离实例统计原始游戏目录
            if (!Directory.Exists(item.Instance.EffectiveGameDir))
            {
                item.SizeText = Loc.T("占用体积：—（目录不存在）");
                continue;
            }

            var cached = InstanceManager.GetCachedSize(item.Instance.Id);
            if (cached is >= 0)
                item.SizeText = Loc.F("占用体积：{0}", BackupService.FormatSize(cached.Value));

            pending.Add(item);
        }

        if (pending.Count == 0) return;

        // 页面不可见时不后台扫描大目录，打开页面后自然会再刷新一次
        if (!IsVisible) return;

        var ids = pending.Select(item => item.Instance.Id).ToList();
        long[] sizes;

        try
        {
            // 走 Core 的带缓存统计：同一实例重复刷新时不会反复全量扫描
            sizes = await Task.Run(() => ids.Select(id => InstanceManager.GetSize(id)).ToArray());
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("统计实例体积失败：{0}", ex.Message));
            sizes = Enumerable.Repeat(0L, pending.Count).ToArray();
        }

        if (!ReferenceEquals(items, _items)) return;

        for (var i = 0; i < pending.Count; i++)
            pending[i].SizeText = Loc.F("占用体积：{0}", BackupService.FormatSize(sizes[i]));
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshAll();

    // ————— 实例：增删改 —————

    private void OnNewInstanceClick(object sender, RoutedEventArgs e)
    {
        var dialog = new InstanceEditorWindow { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;

        var result = InstanceManager.Add(dialog.InstanceName, dialog.GameDirectory, dialog.InstanceNote,
            dialog.Kind, dialog.Executable, dialog.Versions, dialog.IsolationEnabled, dialog.InstanceTags);

        if (!result.Success)
        {
            Notify(result.Message, Loc.T("新建实例"), MessageBoxImage.Warning);
            return;
        }

        // 新建时套用了带启动选项的模板：创建完成后把启动选项一并写上
        if (dialog.HasTemplateLaunchOptions)
        {
            var created = InstanceManager.All.FirstOrDefault(item =>
                string.Equals(item.Name, dialog.InstanceName, StringComparison.OrdinalIgnoreCase));

            if (created is not null)
            {
                var options = InstanceManager.UpdateLaunchOptions(created.Id, dialog.TemplateRunAsAdmin,
                    dialog.TemplatePreferHighPerformanceGpu, dialog.TemplatePriority);

                if (!options.Success) Log.Warn(Loc.F("写入模板启动选项失败：{0}", options.Message));
            }
        }

        ShowNotice(result.Message, false);
        Log.Info(result.Message);
        RefreshInstances();
    }

    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var dialog = new InstanceEditorWindow(instance) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;

        var result = InstanceManager.Update(instance.Id, dialog.InstanceName, dialog.GameDirectory, dialog.InstanceNote,
            dialog.Kind, dialog.Executable, dialog.Versions, dialog.IsolationEnabled, dialog.InstanceTags);

        if (!result.Success)
        {
            Notify(result.Message, Loc.T("编辑实例"), MessageBoxImage.Warning);
            return;
        }

        ShowNotice(Loc.F("实例「{0}」已更新", instance.Name), false);
        RefreshAll();
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var name = TextInputWindow.Ask(
            Window.GetWindow(this),
            Loc.T("重命名实例"),
            Loc.F("为实例「{0}」输入新名称：", instance.Name),
            instance.Name,
            Loc.T("名称不能为空，也不能与其它实例重名。"),
            value => ValidateName(instance, value));

        if (name is null) return;

        var result = InstanceManager.Rename(instance.Id, name);

        if (!result.Success)
        {
            Notify(result.Message, Loc.T("重命名实例"), MessageBoxImage.Warning);
            return;
        }

        ShowNotice(result.Message, false);
        RefreshAll();
    }

    private static string? ValidateName(GameInstance instance, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Loc.T("实例名称不能为空。");

        var duplicated = InstanceManager.All.Any(item =>
            !string.Equals(item.Id, instance.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.Name, value, StringComparison.OrdinalIgnoreCase));

        return duplicated ? Loc.F("实例名称「{0}」已存在。", value) : null;
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        // 导入的实例，游戏目录就在实例数据目录里，删除实例会一并删掉游戏文件，必须提前说清
        var gameInsideInstance = PathGuard.IsInside(instance.InstanceDirectory, instance.GameDir);

        var detail = gameInsideInstance
            ? Loc.F("⚠️ 该实例的游戏目录位于实例数据目录内，其中的游戏文件会被一并删除：\n{0}", instance.GameDir)
            : Loc.F("游戏目录本身不会被删除：\n{0}\n\n会删除实例数据目录：\n{1}", instance.GameDir, instance.InstanceDirectory);

        var choice = ChoiceWindow.Ask(
            Window.GetWindow(this),
            Loc.T("删除实例"),
            Loc.F("确定删除实例「{0}」吗？此操作不可撤销。", instance.Name),
            detail,
            new ChoiceOption(Loc.T("删除实例"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "delete") return;

        var result = InstanceManager.Remove(instance.Id);

        ShowNotice(result.Message, !result.Success);
        if (!result.Success) Notify(result.Message, Loc.T("删除实例"), MessageBoxImage.Warning);

        RefreshAll();
    }

    private async void OnBackupOriginalClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var owner = Window.GetWindow(this);
        var backupPath = BackupService.OriginalBackupPathOf(instance);
        var kindName = GameKinds.DisplayName(instance.Kind);
        var overwrite = false;

        if (Directory.Exists(backupPath))
        {
            var existing = ChoiceWindow.Ask(owner, Loc.T("原版备份已存在"),
                Loc.F("已存在「{0}」原版游戏备份：\n{1}", kindName, backupPath),
                Loc.T("原版备份是按包卸载、恢复原版状态的必要条件；覆盖会删除现有原版备份。"),
                new ChoiceOption(Loc.T("覆盖"), "overwrite", ButtonTone.Danger),
                new ChoiceOption(Loc.T("取消"), "cancel"));

            if (existing != "overwrite") return;
            overwrite = true;
        }

        var choice = ChoiceWindow.Ask(owner, Loc.T("备份原版"),
            Loc.F("将把实例「{0}」的游戏目录备份为原版游戏：\n{1}", instance.Name, instance.GameDir),
            Loc.F("请确认该实例当前是原版状态（未安装任何插件包）。类型：{0}\n备份位置：{1}", kindName, backupPath),
            new ChoiceOption(Loc.T("开始备份"), "backup", ButtonTone.Solid),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "backup") return;

        var progress = ProgressWindow.Open(owner, Loc.T("备份原版"), Loc.T("正在复制原版游戏文件…"));

        try
        {
            var outcome = await Task.Run(() =>
                BackupService.BackupOriginal(instance, overwrite, progress.Sample, progress.Token));

            progress.Finish();

            if (outcome.Success) Notify(outcome.Message, Loc.T("原版备份完成"), MessageBoxImage.Information);
            ShowNotice(outcome.Message, !outcome.Success);
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.T("备份原版失败"), ex);
            ShowNotice(Loc.F("备份原版失败：{0}", ex.Message), true);
        }
    }

    private void OnOpenIsolatedDirClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;
        if (!instance.IsolationEnabled) return;

        if (!IsolationService.EnsureProfile(instance, out var error))
        {
            Notify(Loc.F("隔离目录不可用：{0}", error), Loc.T("打开隔离目录"), MessageBoxImage.Information);
            return;
        }

        var directory = instance.EffectiveGameDir;
        if (!Directory.Exists(directory))
        {
            Notify(Loc.F("隔离目录不存在：\n{0}", directory), Loc.T("打开隔离目录"), MessageBoxImage.Information);
            return;
        }

        ShellHelper.OpenFolder(directory);
    }

    private void OnOpenDirClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var directory = InstanceManager.DirectoryOf(instance.Id);

        if (!Directory.Exists(directory))
        {
            Notify(Loc.F("实例目录不存在：\n{0}", directory), Loc.T("打开实例目录"), MessageBoxImage.Information);
            return;
        }

        ShellHelper.OpenFolder(directory);
    }

    private void OnLaunchOptionsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var dialog = new LaunchOptionsWindow(instance) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;

        ShowNotice(Loc.F("实例「{0}」的启动选项已更新。", instance.Name), false);
        RefreshInstances();
    }

    private async void OnDuplicateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var owner = Window.GetWindow(this);
        var suggested = instance.Name + Loc.T(" 副本");

        var name = TextInputWindow.Ask(owner, Loc.T("复制实例"),
            Loc.F("把实例「{0}」复制成新实例：", instance.Name),
            suggested,
            instance.IsolationEnabled
                ? Loc.T("会创建新的隔离目录，并按包库源文件重建已安装包、包层启用状态与包组合方案。")
                : Loc.T("原实例未开启版本隔离，只会复制实例配置；需要包层请先开启版本隔离。"),
            value =>
            {
                var trimmed = value.Trim();
                if (trimmed.Length == 0) return Loc.T("实例名称不能为空。");
                if (trimmed.Length > 60) return Loc.T("实例名称最多 60 个字符。");
                if (InstanceManager.All.Any(item => string.Equals(item.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
                    return Loc.F("实例名称「{0}」已存在。", trimmed);
                return null;
            });

        if (name is null) return;

        var progress = ProgressWindow.Open(owner, Loc.T("复制实例"),
            Loc.F("正在复制实例「{0}」…", instance.Name));

        (InstanceResult Result, string? InstanceId) outcome;

        try
        {
            outcome = await Task.Run(() =>
                InstanceManager.Duplicate(instance.Id, name, includePackages: true, progress.Sample, progress.Token));
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("复制实例失败：{0}", instance.Name), ex);
            ShowNotice(Loc.F("复制实例失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();

        ShowNotice(outcome.Result.Message, !outcome.Result.Success);
        if (!outcome.Result.Success)
            Notify(outcome.Result.Message, Loc.T("复制实例"), MessageBoxImage.Warning);

        RefreshAll();
    }

    /// <summary>卡片生成后按「是否为当前实例」决定按钮文案与配色。</summary>
    private void OnUseButtonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not OutlineButton button || button.Tag is not GameInstance instance) return;

        var isCurrent = ReferenceEquals(instance, InstanceStore.Current);

        button.Content = isCurrent ? Loc.T("正在使用") : Loc.T("设为当前");
        button.Tone = isCurrent ? ButtonTone.Solid : ButtonTone.Outline;
    }

    private void OnUseClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;
        if (ReferenceEquals(instance, InstanceStore.Current)) return;

        InstanceManager.SetCurrent(instance.Id);
        ShowNotice(Loc.F("已切换当前实例为「{0}」", instance.Name), false);
        RefreshInstances();
    }

    /// <summary>置顶按钮的文案与配色按实例当前是否置顶决定。</summary>
    private void OnPinButtonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not OutlineButton button || button.Tag is not GameInstance instance) return;

        button.Content = instance.Pinned ? Loc.T("取消置顶") : Loc.T("置顶");
        button.Tone = instance.Pinned ? ButtonTone.Solid : ButtonTone.Outline;
    }

    /// <summary>卡片上的健康标识：跳到「工具与清理」并用完整体检检查这个实例。</summary>
    private void OnHealthBadgeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;

        var instance = (element.DataContext as InstanceCardItem)?.Instance ?? element.Tag as GameInstance;
        if (instance is null) return;

        (Window.GetWindow(this) as MainWindow)?.OpenHealthForInstance(instance);
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var result = InstanceManager.SetPinned(instance.Id, !instance.Pinned);
        ShowNotice(result.Message, !result.Success);
        if (!result.Success) Notify(result.Message, Loc.T("置顶实例"), MessageBoxImage.Warning);

        RefreshInstances();
    }

    private async void OnLaunchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        if (GameSessionHub.IsRunning)
        {
            ShowNotice(Loc.T("游戏已经在运行中，请先关闭游戏。"), true);
            return;
        }

        // 同文件夹多实例时这里会先弹「选哪个版本」；用户取消时 error 为空，不当失败处理
        var (started, error) = await GameSessionHub.TryLaunchPickedAsync(Window.GetWindow(this), instance);
        if (!started)
        {
            if (error is null) return;

            // 失败原因由「启动失败自动诊断」弹窗展示
            ShowNotice(error, true);
            return;
        }

        ShowNotice(Loc.F("已启动实例「{0}」，游戏输出见「运行日志」页。", instance.Name), false);
        Log.Info(Loc.F("界面：已启动实例「{0}」", instance.Name));
    }

    // ————— 实例：导入 / 导出 —————

    /// <summary>导出实例统一使用 .HMOLp 专有格式扩展名。</summary>
    private static string EnsureExportExtension(string fileName)
        => Path.ChangeExtension(fileName, InstancePackageFormat.Extension);

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        var owner = Window.GetWindow(this);
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("导出实例"),
            FileName = $"{PathGuard.SanitizeFileName(instance.Name)}{InstancePackageFormat.Extension}",
            DefaultExt = InstancePackageFormat.Extension,
            AddExtension = false,
            Filter = Loc.F("HMOL 实例包 (*{0})|*{0}", InstancePackageFormat.Extension)
        };

        var confirmed = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (confirmed != true) return;

        var target = EnsureExportExtension(dialog.FileName);

        // Core 不会覆盖已存在的文件，这里先让用户明确选择再删，避免导出到一半才报错
        if (File.Exists(target))
        {
            var choice = ChoiceWindow.Ask(owner, Loc.T("文件已存在"),
                Loc.F("目标文件已存在：\n{0}", target),
                Loc.T("覆盖会先删除该文件，然后重新导出。"),
                new ChoiceOption(Loc.T("覆盖"), "overwrite", ButtonTone.Danger),
                new ChoiceOption(Loc.T("取消"), "cancel"));

            if (choice != "overwrite") return;

            try
            {
                File.Delete(target);
            }
            catch (Exception ex)
            {
                Notify(Loc.F("无法删除已有文件：{0}", ex.Message), Loc.T("导出实例"), MessageBoxImage.Warning);
                return;
            }
        }

        // 锁定设置：已锁定的实例导出时沿用原锁定（硬锁不能靠转发绕开）；未锁定的实例在导出时选择
        IReadOnlyCollection<string> exportLocks;
        if (instance.IsAntiCheatLocked)
        {
            exportLocks = instance.LockedSettings;
        }
        else
        {
            var lockChoice = ChoiceWindow.Ask(owner, Loc.T("锁定设置（导出）"),
                Loc.T("可以把「强制开启联机反作弊」写进这次导出的实例包。"),
                Loc.T("被锁定的实例导入后无法在设置里关闭反作弊，启动时一定会执行环境校验；联机补丁也开启反作弊时，检测到外挂会拦截开局。本次选择只写入导出的实例包，不会改动本机实例。"),
                new ChoiceOption(Loc.T("不锁定"), "none"),
                new ChoiceOption(Loc.T("强制开启反作弊（锁定）"), "anticheat", ButtonTone.Solid));

            if (lockChoice is null) return;

            exportLocks = lockChoice == "anticheat" ? [InstanceLockKinds.AntiCheat] : [];
        }

        // 压缩力度让用户定：GB 级实例上 Deflate 的 CPU 开销能差好几倍，而包大小通常只差几个百分点
        var levelChoice = ChoiceWindow.Ask(owner, Loc.T("导出压缩级别"),
            Loc.T("选择导出时的压缩力度。"),
            Loc.T("「快速」耗时明显更短，包会略大几个百分点——游戏资源大多本身已压过，实际差距通常很小；") +
            Loc.T("「最小」更省空间，但在大实例上会慢不少。"),
            new ChoiceOption(Loc.T("快速"), "fast", ButtonTone.Solid),
            new ChoiceOption(Loc.T("最小"), "small"));

        if (levelChoice is null) return;

        var level = levelChoice == "fast" ? CompressionLevel.Fastest : CompressionLevel.Optimal;

        var progress = ProgressWindow.Open(owner, Loc.T("导出实例"), Loc.F("正在导出「{0}」…", instance.Name));

        try
        {
            var id = instance.Id;
            var result = await Task.Run(() =>
                InstanceManager.Export(id, target, level, progress.Sample, progress.Token, exportLocks));

            progress.Finish();

            if (result.Success) Notify(result.Message, Loc.T("导出完成"), MessageBoxImage.Information);
            ShowNotice(result.Message, !result.Success);
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("导出实例失败：{0}", instance.Name), ex);
            ShowNotice(Loc.F("导出失败：{0}", ex.Message), true);
        }
    }

    private void OnTemplatesClick(object sender, RoutedEventArgs e)
    {
        var window = new InstanceTemplatesWindow { Owner = Window.GetWindow(this) };
        window.ShowDialog();
        RefreshInstances();
    }

    /// <summary>把实例配置编码成分享码并展示（不含游戏文件与存档）。</summary>
    private void OnShareClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameInstance instance }) return;

        try
        {
            var code = InstanceShareCode.Encode(instance);
            ShareCodeWindow.Show(Window.GetWindow(this), Loc.T("分享实例配置"),
                Loc.F("把下面的分享码发给对方，对方在「导入实例」里选择「粘贴分享码导入」即可还原实例「{0}」的配置（不含游戏文件与存档）：", instance.Name),
                code,
                Loc.T("分享码只包含实例配置（类型、隔离开关、启动选项、标签与多版本），不包含游戏文件、存档与绝对路径。"));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("生成配置分享码失败：{0}", instance.Name), ex);
            ShowNotice(Loc.F("生成分享码失败：{0}", ex.Message), true);
        }
    }

    private async void OnImportInstanceClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);

        var mode = ChoiceWindow.Ask(owner, Loc.T("导入实例"),
            Loc.T("选择导入方式："),
            Loc.T("「从实例包导入」会解压并复制完整的游戏文件；「粘贴分享码导入」只还原实例配置，随后选择本机的游戏目录即可，不会复制游戏本体。"),
            new ChoiceOption(Loc.T("从实例包导入"), "archive", ButtonTone.Solid),
            new ChoiceOption(Loc.T("粘贴分享码导入"), "code"),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (mode is null or "cancel") return;

        if (mode == "code")
        {
            ImportFromShareCode();
            return;
        }

        var importPattern = "*" + InstancePackageFormat.Extension + ";" + ArchiveFormats.PickPattern;
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("导入实例"),
            Filter = Loc.F("HMOL 实例包 ({0})|{1}|所有文件 (*.*)|*.*", importPattern, importPattern),
            CheckFileExists = true,
            Multiselect = false
        };

        var confirmed = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (confirmed != true) return;

        var source = dialog.FileName;

        var choice = ChoiceWindow.Ask(owner, Loc.T("导入实例"),
            Loc.F("将从此文件导入一个新实例：\n{0}", source),
            Loc.T("导入会解压其中的游戏文件并复制到数据目录，可能耗时较久；同名实例会自动改名。"),
            new ChoiceOption(Loc.T("开始导入"), "import", ButtonTone.Solid),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "import") return;

        var progress = ProgressWindow.Open(owner, Loc.T("导入实例"), Loc.T("正在解压并复制游戏文件…"));

        try
        {
            var (result, instanceId) = await Task.Run(() =>
                InstanceManager.Import(source, progress.Sample, progress.Token));

            progress.Finish();

            if (result.Success)
            {
                if (instanceId is not null) InstanceManager.SetCurrent(instanceId);

                Notify(result.Message, Loc.T("导入完成"), MessageBoxImage.Information);
                RefreshAll();
            }
            else
            {
                Notify(result.Message, Loc.T("导入失败"), MessageBoxImage.Warning);
            }

            ShowNotice(result.Message, !result.Success);
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("导入实例失败：{0}", source), ex);
            ShowNotice(Loc.F("导入失败：{0}", ex.Message), true);
        }
    }

    /// <summary>从实例配置分享码导入：粘贴 → 解析 → 选择本机游戏目录 → 确认 → 创建实例。</summary>
    private async void ImportFromShareCode()
    {
        var owner = Window.GetWindow(this);

        var text = ShareInputWindow.Ask(owner, Loc.T("从分享码导入实例"),
            Loc.T("把对方发来的实例配置分享码粘贴到下面："),
            Loc.T("分享码只包含实例配置，不包含游戏文件与存档；导入时需要选择本机的游戏目录。"),
            raw => InstanceShareCode.TryDecode(raw, out _, out var error) ? error : null);

        if (text is null) return;

        if (!InstanceShareCode.TryDecode(text, out var payload, out var error) || payload is null)
        {
            Notify(error, Loc.T("从分享码导入实例"), MessageBoxImage.Warning);
            return;
        }

        var kindName = GameKinds.DisplayName(payload.Kind);
        var folderDialog = new OpenFolderDialog
        {
            Title = Loc.F("选择「{0}」的游戏目录", kindName),
            Multiselect = false
        };

        if (folderDialog.ShowDialog(owner) != true) return;

        var gameDir = GameLocator.NormalizePath(folderDialog.FolderName);
        var tagsText = payload.Tags.Count > 0 ? string.Join("、", payload.Tags) : Loc.T("无");
        var lockedText = payload.LockedSettings.Count > 0
            ? "\n" + Loc.F("锁定设置：{0}（导入后无法关闭）", InstanceLockKinds.Describe(payload.LockedSettings))
            : string.Empty;
        var detail = Loc.F("实例名称：{0}\n游戏类型：{1}\n游戏目录：{2}\n版本隔离：{3}\n标签：{4}\n启动选项：{5}",
            payload.Name.Length > 0 ? payload.Name : Loc.T("导入的实例"),
            kindName,
            gameDir,
            payload.IsolationEnabled ? Loc.T("开启") : Loc.T("关闭"),
            tagsText,
            DescribeShareLaunchOptions(payload)) + lockedText;

        var confirm = ChoiceWindow.Ask(owner, Loc.T("从分享码导入实例"),
            Loc.T("确认用下面的配置创建实例？"),
            detail,
            new ChoiceOption(Loc.T("导入"), "import", ButtonTone.Solid),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (confirm != "import") return;

        var progress = ProgressWindow.Open(owner, Loc.T("从分享码导入实例"), Loc.T("正在创建实例…"),
            indeterminate: true, canCancel: false);

        try
        {
            var (result, instanceId) = await Task.Run(() =>
            {
                var importResult = InstanceShareCode.Import(payload, gameDir, out var id);
                return (importResult, id);
            });

            progress.Finish();

            if (!result.Success)
            {
                Notify(result.Message, Loc.T("导入失败"), MessageBoxImage.Warning);
                ShowNotice(result.Message, true);
                return;
            }

            if (instanceId is not null) InstanceManager.SetCurrent(instanceId);

            Notify(result.Message, Loc.T("导入完成"), MessageBoxImage.Information);
            ShowNotice(result.Message, false);
            RefreshAll();
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.T("从分享码导入实例失败"), ex);
            ShowNotice(Loc.F("导入失败：{0}", ex.Message), true);
        }
    }

    private static string DescribeShareLaunchOptions(InstanceSharePayload payload)
    {
        var parts = new List<string>();

        if (payload.RunAsAdmin) parts.Add(Loc.T("管理员运行"));
        if (payload.PreferHighPerformanceGpu) parts.Add(Loc.T("独显优先"));

        if (!string.Equals(payload.ProcessPriority, "Normal", StringComparison.OrdinalIgnoreCase))
            parts.Add(Loc.F("优先级 {0}", payload.ProcessPriority));

        return parts.Count == 0 ? Loc.T("默认") : string.Join("、", parts);
    }

    private void OnDismissNoticeClick(object sender, RoutedEventArgs e)
        => BarNotice.Visibility = Visibility.Collapsed;

    // ————— 提示 —————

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
        // 页面已有提示条，不再叠弹窗
        ShowNotice(message, icon == MessageBoxImage.Warning || icon == MessageBoxImage.Error);
    }
}
