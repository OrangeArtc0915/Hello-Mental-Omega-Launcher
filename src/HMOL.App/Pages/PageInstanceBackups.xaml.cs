using System.IO;
using System.Windows;
using System.Windows.Input;
using HMOL.App.Animation;
using HMOL.App.Controls;
using HMOL.App.Controls.Svg;
using HMOL.App.Windows;
using HMOL.Core.Backup;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.App.Pages;

/// <summary>备份列表里的一行。列表每次刷新整体重建，选中态由重建时带入。</summary>
public sealed class BackupRowItem
{
    public BackupRowItem(BackupEntry entry, bool isSelected)
    {
        Entry = entry;
        IsSelected = isSelected;
    }

    public BackupEntry Entry { get; }

    public bool IsSelected { get; }

    public string Title => Entry.Kind == BackupKind.Original
        ? BackupService.OriginalDisplayName(Entry.GameKind ?? GameKind.MentalOmega, Entry.SourceInstance)
        : Entry.Name;

    public string KindText => Entry.KindText;

    public string Icon => Entry.Kind == BackupKind.Original ? "lucide/file-box" : "lucide/save";

    public string Detail
    {
        get
        {
            var created = Entry.CreatedAt is null ? Loc.T("时间未知") : Entry.CreatedAt.Value.ToString("yyyy-MM-dd HH:mm");
            var source = string.IsNullOrWhiteSpace(Entry.SourceInstance) ? string.Empty : Loc.F(" · 来源：{0}", Entry.SourceInstance);

            return Loc.F("{0} 个文件 · {1} · {2}{3}", Entry.FileCount, BackupService.FormatSize(Entry.SizeBytes), created, source);
        }
    }
}

/// <summary>实例管理 → 备份管理：创建 / 备份原版 / 还原 / 删除备份。</summary>
public partial class PageInstanceBackups : LauncherPage
{
    private readonly PageAnimator _anim = new("instbackup:");

    private List<BackupRowItem> _backupRows = [];
    private BackupRowItem? _selectedBackup;
    private bool _subscribed;

    public PageInstanceBackups()
    {
        InitializeComponent();
        _anim.Group(0, HeaderBackups);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _ = RefreshBackupsAsync();
    }

    public override bool HandlesEnterAnimation => true;

    public override void OnEnter()
    {
        _ = RefreshBackupsAsync();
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
        if (Dispatcher.CheckAccess()) UpdateBackupTarget();
        else Dispatcher.InvokeAsync(UpdateBackupTarget);
    }

    private void UpdateBackupTarget()
    {
        if (LabBackupTarget is null) return;

        var instance = InstanceManager.Current;
        var ready = instance is not null;

        LabBackupTarget.Text = ready
            ? Loc.F("备份对象 = 当前实例「{0}」\n{1}", instance!.Name, instance.EffectiveGameDir)
            : Loc.T("还没有当前实例：请先把某个实例设为当前实例，再创建备份或还原。");

        BtnBackup.IsEnabled = ready;
        BtnBackupOriginal.IsEnabled = ready;
        BtnRestore.IsEnabled = ready && _selectedBackup is not null;
        BtnDeleteBackup.IsEnabled = _selectedBackup is not null;
    }

    private async Task RefreshBackupsAsync()
    {
        if (PanBackups is null) return;

        var selectedPath = _selectedBackup?.Entry.Path;

        IReadOnlyList<BackupEntry> entries;
        try
        {
            // 统计每个备份的文件数与体积要遍历目录，放后台
            entries = await Task.Run(BackupService.List);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("枚举备份失败"), ex);
            ShowNotice(Loc.F("读取备份列表失败：{0}", ex.Message), true);
            return;
        }

        _backupRows = entries
            .Select(entry => new BackupRowItem(entry, string.Equals(entry.Path, selectedPath, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (_selectedBackup is not null && _backupRows.All(row => !row.IsSelected)) _selectedBackup = null;

        PanBackups.ItemsSource = _backupRows;
        LabBackupEmpty.Visibility = _backupRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateBackupTarget();
    }

    private void OnRefreshBackupsClick(object sender, RoutedEventArgs e) => _ = RefreshBackupsAsync();

    private void OnBackupRowEnter(object sender, MouseEventArgs e) => _anim.HoverShift(sender as FrameworkElement, 3);

    private void OnBackupRowLeave(object sender, MouseEventArgs e) => _anim.HoverShift(sender as FrameworkElement, 0);

    private void OnBackupRowClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: BackupRowItem row }) return;

        _selectedBackup = ReferenceEquals(row, _selectedBackup) ? null : row;

        var selectedPath = _selectedBackup?.Entry.Path;
        PanBackups.ItemsSource = _backupRows
            .Select(item => new BackupRowItem(item.Entry,
                string.Equals(item.Entry.Path, selectedPath, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        UpdateBackupTarget();
    }

    private async void OnBackupClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        var owner = Window.GetWindow(this);
        var defaultName = $"{instance.Name}_{DateTime.Now:yyyyMMdd_HHmmss}";

        var name = TextInputWindow.Ask(owner, Loc.T("创建备份"),
            Loc.F("为当前实例「{0}」创建备份：", instance.Name),
            defaultName,
            Loc.T("备份名称不能使用 MO / mo / Mo / mO / MO.mo.mO / 原版 / 原版游戏 等保留名，最多 100 字符。"),
            value => BackupService.IsValidName(value, out var error) ? null : error);

        if (name is null) return;

        var overwrite = false;
        var target = BackupService.PathOf(name);

        if (Directory.Exists(target))
        {
            var choice = ChoiceWindow.Ask(owner, Loc.T("备份已存在"),
                Loc.F("已存在同名备份：\n{0}", target),
                Loc.T("覆盖会删除原备份后重新备份，原备份不可恢复。"),
                new ChoiceOption(Loc.T("覆盖"), "overwrite", ButtonTone.Danger),
                new ChoiceOption(Loc.T("取消"), "cancel"));

            if (choice != "overwrite") return;
            overwrite = true;
        }

        var progress = ProgressWindow.Open(owner, Loc.T("备份游戏"), Loc.F("正在备份「{0}」…", instance.Name));

        try
        {
            var packages = instance.InstalledPackages
                .ToDictionary(pair => pair.Key, pair => pair.Value.ToList());

            var outcome = await Task.Run(() => BackupService.Backup(
                instance.EffectiveGameDir, name, instance.Id, instance.Name, packages, overwrite,
                progress.Sample, progress.Token));

            progress.Finish();

            if (outcome.Success) Notify(outcome.Message, Loc.T("备份完成"), MessageBoxImage.Information);
            ShowNotice(outcome.Message, !outcome.Success);

            await RefreshBackupsAsync();
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("备份失败：{0}", name), ex);
            ShowNotice(Loc.F("备份失败：{0}", ex.Message), true);
        }
    }

    private async void OnBackupOriginalClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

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
            Loc.F("将把当前实例「{0}」的游戏目录备份为原版游戏：\n{1}", instance.Name, instance.GameDir),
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

            await RefreshBackupsAsync();
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.T("备份原版失败"), ex);
            ShowNotice(Loc.F("备份原版失败：{0}", ex.Message), true);
        }
    }

    private async void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        var backup = _selectedBackup;

        if (instance is null || backup is null) return;

        var owner = Window.GetWindow(this);

        // 导入出来的实例，游戏目录就是实例数据目录，安装记录也在里面，替换后会被一并清掉
        var recordsInsideGameDir = PathGuard.IsInside(instance.EffectiveGameDir, instance.InstallRecordsDirectory);

        var detail = Loc.T("目标目录中的所有现有文件与子目录都会被替换，此操作不可撤销。") +
                     (recordsInsideGameDir
                         ? Loc.T("\n\n⚠️ 该实例的安装记录就位于游戏目录内，还原后会被清除。")
                         : string.Empty);

        var choice = ChoiceWindow.Ask(owner, Loc.T("⚠️ 还原确认"),
            Loc.F("将把备份「{0}」还原到当前实例「{1}」：\n{2}", backup.Title, instance.Name, instance.EffectiveGameDir),
            detail,
            new ChoiceOption(Loc.T("确认还原"), "restore", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "restore") return;

        var progress = ProgressWindow.Open(owner, Loc.T("还原备份"), Loc.F("正在从「{0}」还原…", backup.Title));

        try
        {
            var source = backup.Entry.Path;
            var target = instance.EffectiveGameDir;

            var outcome = await Task.Run(() =>
                BackupService.Restore(source, target, progress.Sample, progress.Token,
                    instance.Kind, instance.EffectiveExecutable));

            progress.Finish();

            if (outcome.Success) Notify(outcome.Message, Loc.T("还原完成"), MessageBoxImage.Information);
            ShowNotice(outcome.Message, !outcome.Success);

            await RefreshBackupsAsync();
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("还原备份失败：{0}", backup.Entry.Path), ex);
            ShowNotice(Loc.F("还原失败：{0}", ex.Message), true);
        }
    }

    private async void OnDeleteBackupClick(object sender, RoutedEventArgs e)
    {
        var backup = _selectedBackup;
        if (backup is null) return;

        var owner = Window.GetWindow(this);

        var detail = backup.Entry.Kind == BackupKind.Original
            ? Loc.T("原版备份被删除后，对应类型的按包卸载与「恢复原版状态」都不可用，需要在实例卡片上重新执行「备份原版」。")
            : Loc.T("备份目录会被整个删除，备份里的游戏文件无法找回。");

        var choice = ChoiceWindow.Ask(owner, Loc.T("删除备份"),
            Loc.F("确定删除备份「{0}」吗？", backup.Title),
            detail,
            new ChoiceOption(Loc.T("删除备份"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "delete") return;

        // 目录删除本身无法中断，因此这个操作不给「取消」按钮，避免给出无效的取消承诺
        var progress = ProgressWindow.Open(owner, Loc.T("删除备份"), Loc.F("正在删除「{0}」…", backup.Title), canCancel: false);

        try
        {
            var directory = backup.Entry.Path;

            await Task.Run(() =>
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            });

            progress.Finish();
            ShowNotice(Loc.F("备份「{0}」已删除", backup.Title), false);
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("删除备份失败：{0}", backup.Entry.Path), ex);
            Notify(Loc.F("删除备份失败：{0}", ex.Message), Loc.T("删除备份"), MessageBoxImage.Warning);
        }

        _selectedBackup = null;
        await RefreshBackupsAsync();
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
