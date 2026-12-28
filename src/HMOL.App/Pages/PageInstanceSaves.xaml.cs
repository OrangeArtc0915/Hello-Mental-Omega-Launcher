using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using HMOL.App.Animation;
using HMOL.App.Controls;
using HMOL.App.Controls.Svg;
using HMOL.App.Windows;
using HMOL.Core.App;
using HMOL.Core.Instances;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using Microsoft.Win32;

namespace HMOL.App.Pages;

/// <summary>存档列表里的一行：支持多选导出 / 删除。</summary>
public sealed class SaveRowItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public SaveRowItem(SaveFileEntry entry)
    {
        Entry = entry;
    }

    public SaveFileEntry Entry { get; }

    public string Name => Entry.Name;

    public string RelativePath => Entry.RelativePath;

    public string Detail => Loc.F("{0} · {1}", Entry.Kind, Entry.Detail);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>实例管理 → 存档管理：当前实例的存档、对局记录与本地备份。</summary>
public partial class PageInstanceSaves : LauncherPage
{
    private readonly PageAnimator _anim = new("instsave:");

    private List<SaveRowItem> _saveRows = [];
    private List<SaveBackupEntry> _saveBackups = [];
    private bool _subscribed;

    public PageInstanceSaves()
    {
        InitializeComponent();
        _anim.Group(0, HeaderSaves);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        _ = RefreshSavesAsync();
    }

    public override bool HandlesEnterAnimation => true;

    public override void OnEnter()
    {
        _ = RefreshSavesAsync();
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
        if (Dispatcher.CheckAccess()) _ = RefreshSavesAsync();
        else Dispatcher.InvokeAsync(() => _ = RefreshSavesAsync());
    }

    private async Task RefreshSavesAsync()
    {
        if (PanSaves is null) return;

        var instance = InstanceManager.Current;
        if (instance is null)
        {
            LabSaveTarget.Text = Loc.T("请先选择一个当前实例，再管理该实例的存档。");
            PanSaves.ItemsSource = null;
            PanSaves.Visibility = Visibility.Collapsed;
            LabSavesEmpty.Visibility = Visibility.Visible;
            LstSaveBackups.ItemsSource = null;
            LstSaveBackups.Visibility = Visibility.Collapsed;
            LabSaveBackupsEmpty.Visibility = Visibility.Visible;
            LabSaveBackupsEmpty.Text = Loc.T("还没有存档备份。");
            return;
        }

        IReadOnlyList<SaveFileEntry> saves;
        IReadOnlyList<SaveBackupEntry> backups;

        try
        {
            saves = await Task.Run(() => SaveGameService.ListSaves(instance));
            backups = await Task.Run(() => SaveGameService.ListBackups(instance));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("读取存档列表失败：{0}", ex.Message));
            return;
        }

        if (!ReferenceEquals(instance, InstanceManager.Current)) return;

        _saveRows = saves.Select(entry => new SaveRowItem(entry)).ToList();
        _saveBackups = backups.ToList();

        PanSaves.ItemsSource = _saveRows;
        PanSaves.Visibility = _saveRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        LabSavesEmpty.Visibility = _saveRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        LstSaveBackups.ItemsSource = _saveBackups;
        LstSaveBackups.Visibility = _saveBackups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        LabSaveBackupsEmpty.Visibility = _saveBackups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LabSaveBackupsEmpty.Text = Loc.T("还没有存档备份。");

        LabSaveTarget.Text = Loc.F("当前实例：{0} · 存档目录：{1}", instance.Name, instance.EffectiveGameDir);
    }

    private async void OnRefreshSavesClick(object sender, RoutedEventArgs e) => await RefreshSavesAsync();

    private async void OnBackupSavesClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        var owner = Window.GetWindow(this);
        var progress = ProgressWindow.Open(owner, Loc.T("备份存档"), Loc.T("正在备份存档与对局记录…"),
            indeterminate: true, canCancel: false);

        var (ok, message) = await Task.Run(() =>
        {
            var result = SaveGameService.Backup(instance, auto: false, out var text);
            return (result, text);
        });

        progress.Finish();

        ShowNotice(message, !ok);
        Notify(message, Loc.T("备份存档"), ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        await RefreshSavesAsync();
    }

    private async void OnRestoreSaveBackupClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        if (LstSaveBackups.SelectedItem is not SaveBackupEntry backup)
        {
            Notify(Loc.T("请先在右侧列表里选择一个存档备份。"), Loc.T("存档管理"), MessageBoxImage.Information);
            return;
        }

        var owner = Window.GetWindow(this);
        var choice = ChoiceWindow.Ask(owner, Loc.T("还原存档备份"),
            Loc.F("用备份「{0}」替换当前实例的存档与对局记录？", backup.Name),
            Loc.F("{0}\n\n当前存档目录里的同名文件会被覆盖，备份里没有的文件也会被清掉。", backup.Detail),
            new ChoiceOption(Loc.T("还原"), "restore", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "restore") return;

        var progress = ProgressWindow.Open(owner, Loc.T("还原存档备份"), Loc.T("正在还原存档…"));
        (bool Success, string Message) result;

        try
        {
            result = await Task.Run(() => SaveGameService.Restore(instance, backup, progress.Sample, progress.Token));
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("还原存档备份失败：{0}", backup.Name), ex);
            ShowNotice(Loc.F("还原存档失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();

        ShowNotice(result.Message, !result.Success);
        Notify(result.Message, Loc.T("还原存档备份"),
            result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        await RefreshSavesAsync();
    }

    private async void OnImportSavesClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        var owner = Window.GetWindow(this);
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("导入存档"),
            Filter = Loc.T("存档压缩包或单个存档文件 (*.zip;*.sav;*.yro)|*.zip;*.sav;*.yro|所有文件 (*.*)|*.*"),
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(owner) != true) return;

        var progress = ProgressWindow.Open(owner, Loc.T("导入存档"), Loc.T("正在导入存档…"));
        (bool Success, string Message) result;

        try
        {
            result = await Task.Run(() => SaveGameService.Import(instance, dialog.FileName, progress.Sample, progress.Token));
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("导入存档失败：{0}", dialog.FileName), ex);
            ShowNotice(Loc.F("导入存档失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();

        ShowNotice(result.Message, !result.Success);
        Notify(result.Message, Loc.T("导入存档"), result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        await RefreshSavesAsync();
    }

    private async void OnExportSavesClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        var selected = _saveRows.Where(row => row.IsSelected).Select(row => row.Entry).ToList();
        if (selected.Count == 0 && _saveRows.Count == 0)
        {
            Notify(Loc.T("当前实例里没有可导出的存档。"), Loc.T("导出存档"), MessageBoxImage.Information);
            return;
        }

        var owner = Window.GetWindow(this);
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("导出存档"),
            FileName = $"{instance.Name}_saves_{DateTime.Now:yyyyMMdd_HHmmss}.zip",
            Filter = Loc.T("压缩包 (*.zip)|*.zip")
        };

        if (dialog.ShowDialog(owner) != true) return;

        var progress = ProgressWindow.Open(owner, Loc.T("导出存档"), Loc.T("正在导出存档…"));
        (bool Success, string Message) result;

        try
        {
            result = await Task.Run(() =>
                SaveGameService.Export(instance, selected.Count > 0 ? selected : null, dialog.FileName,
                    progress.Sample, progress.Token));
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.T("导出存档失败"), ex);
            ShowNotice(Loc.F("导出存档失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();

        ShowNotice(result.Message, !result.Success);
        Notify(result.Message, Loc.T("导出存档"), result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void OnDeleteSavesClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        var selected = _saveRows.Where(row => row.IsSelected).Select(row => row.Entry).ToList();
        if (selected.Count == 0)
        {
            Notify(Loc.T("请先勾选要删除的存档或对局记录。"), Loc.T("存档管理"), MessageBoxImage.Information);
            return;
        }

        var owner = Window.GetWindow(this);
        var choice = ChoiceWindow.Ask(owner, Loc.T("删除所选存档"),
            Loc.F("删除选中的 {0} 个存档文件？", selected.Count),
            string.Join("\n", selected.Take(6).Select(item => "  · " + item.RelativePath)) +
            (selected.Count > 6 ? Loc.F("\n  … 另外 {0} 个", selected.Count - 6) : string.Empty) + "\n\n" +
            Loc.T("此操作不可撤销；如果已经创建了存档备份，可以稍后从备份还原。"),
            new ChoiceOption(Loc.T("删除所选"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "delete") return;

        var (deleted, failed) = SaveGameService.DeleteSaves(instance, selected);
        var message = failed > 0
            ? Loc.F("已删除 {0} 个存档文件，{1} 个删除失败。", deleted, failed)
            : Loc.F("已删除 {0} 个存档文件。", deleted);

        ShowNotice(message, failed > 0);
        Notify(message, Loc.T("删除所选存档"), failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        await RefreshSavesAsync();
    }

    private async void OnDeleteSaveBackupClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        if (LstSaveBackups.SelectedItem is not SaveBackupEntry backup)
        {
            Notify(Loc.T("请先在右侧列表里选择一个存档备份。"), Loc.T("存档管理"), MessageBoxImage.Information);
            return;
        }

        var owner = Window.GetWindow(this);
        var choice = ChoiceWindow.Ask(owner, Loc.T("删除存档备份"),
            Loc.F("删除存档备份「{0}」？", backup.Name),
            Loc.F("{0}\n\n只删除启动器数据目录里的这份备份，不会动当前存档。", backup.Detail),
            new ChoiceOption(Loc.T("删除"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "delete") return;

        var ok = SaveGameService.DeleteBackup(backup, out var message);
        ShowNotice(message, !ok);
        Notify(message, Loc.T("删除存档备份"), ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        await RefreshSavesAsync();
    }

    private async void OnCleanSaveBackupsClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        var owner = Window.GetWindow(this);
        var keep = Math.Max(1, SettingsStore.Current.SaveBackupKeepCount);

        var choice = ChoiceWindow.Ask(owner, Loc.T("清理旧备份"),
            Loc.F("保留最近 {0} 份存档备份，删除其余旧备份？", keep),
            Loc.T("只删除启动器数据目录里的旧存档备份，不会动当前存档，也不会动其它类型的游戏备份。"),
            new ChoiceOption(Loc.T("清理"), "clean", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "clean") return;

        int removed;
        try
        {
            removed = await Task.Run(() => SaveGameService.PruneOldBackups(instance));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("清理旧存档备份失败"), ex);
            ShowNotice(Loc.F("清理失败：{0}", ex.Message), true);
            return;
        }

        var message = removed > 0
            ? Loc.F("已清理 {0} 份旧存档备份（保留最近 {1} 份）。", removed, keep)
            : Loc.T("没有需要清理的旧存档备份。");

        ShowNotice(message, false);
        Notify(message, Loc.T("清理旧备份"), MessageBoxImage.Information);
        await RefreshSavesAsync();
    }

    private void OnSelectAllSavesClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _saveRows) row.IsSelected = true;
    }

    private void OnClearSaveSelectionClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _saveRows) row.IsSelected = false;
    }

    private void OnExportSaveBackupClick(object sender, RoutedEventArgs e)
    {
        if (LstSaveBackups.SelectedItem is not SaveBackupEntry backup)
        {
            Notify(Loc.T("请先在右侧列表里选择一个存档备份。"), Loc.T("存档管理"), MessageBoxImage.Information);
            return;
        }

        var owner = Window.GetWindow(this);
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("导出选中备份"),
            FileName = $"{backup.Name}_savebackup.zip",
            DefaultExt = ".zip",
            Filter = Loc.T("压缩包 (*.zip)|*.zip")
        };

        if (dialog.ShowDialog(owner) != true) return;

        var (ok, message) = SaveGameService.ExportBackup(backup, dialog.FileName);
        ShowNotice(message, !ok);
        Notify(message, Loc.T("导出选中备份"), ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void OnImportSaveBackupClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null) return;

        var owner = Window.GetWindow(this);
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("导入备份"),
            Filter = Loc.T("压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*"),
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(owner) != true) return;

        var choice = ChoiceWindow.Ask(owner, Loc.T("导入备份"),
            Loc.T("把这个存档备份文件导入当前实例的备份列表？"),
            Loc.F("{0}\n\n导入后不会直接覆盖当前存档，需要在备份列表里选中它再点「还原选中备份」。", dialog.FileName),
            new ChoiceOption(Loc.T("导入"), "import", ButtonTone.Solid),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "import") return;

        (bool Success, string Message) result;
        try
        {
            result = await Task.Run(() => SaveGameService.ImportBackup(instance, dialog.FileName));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入存档备份失败：{0}", dialog.FileName), ex);
            ShowNotice(Loc.F("导入存档备份失败：{0}", ex.Message), true);
            return;
        }

        ShowNotice(result.Message, !result.Success);
        Notify(result.Message, Loc.T("导入备份"),
            result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        await RefreshSavesAsync();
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
