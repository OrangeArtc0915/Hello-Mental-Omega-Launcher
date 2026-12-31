using System.IO;
using System.Windows;
using HMOL.App.Controls;
using HMOL.App.Controls.Svg;
using HMOL.App.Windows;
using HMOL.Core.Backup;
using HMOL.Core.Games;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using Microsoft.Win32;

namespace HMOL.App.Pages;

/// <summary>原版备份列表里的一行。</summary>
public sealed class OriginalBackupRowItem
{
    public OriginalBackupRowItem(BackupEntry entry)
    {
        Entry = entry;
    }

    public BackupEntry Entry { get; }

    public string Title => BackupService.OriginalDisplayName(Entry.GameKind ?? GameKind.MentalOmega, Entry.SourceInstance);

    public string KindText => Entry.KindText;

    public string PathText => Entry.Path;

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

/// <summary>
/// 实例管理 → 原版备份：配置原版游戏文件备份的唯一入口。
/// 还没有任何原版备份时，实例管理的其他子页保持锁定；任意一份备份存在即解锁。
/// </summary>
public partial class PageOriginalBackups : LauncherPage
{
    private bool _busy;

    public PageOriginalBackups()
    {
        InitializeComponent();
        Loaded += (_, _) => _ = RefreshAsync();
        Unloaded += (_, _) => { };
        _ = RefreshAsync();
    }

    public override void OnEnter() => _ = RefreshAsync();

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (PanOriginals is null) return;

        IReadOnlyList<BackupEntry> entries;
        try
        {
            entries = await Task.Run(BackupService.ListOriginals);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("枚举原版备份失败"), ex);
            ShowNotice(Loc.F("读取原版备份列表失败：{0}", ex.Message), true);
            return;
        }

        PanOriginals.ItemsSource = entries.Select(entry => new OriginalBackupRowItem(entry)).ToList();
        LabEmpty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var configured = entries.Count > 0;
        LabLockStatus.Text = configured
            ? Loc.T("已配置原版备份，实例管理的其他功能已解锁")
            : Loc.T("尚未配置原版备份：请先选择游戏目录完成备份");
        LabLockStatus.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            configured ? "Text.Primary" : "Status.Danger");

        (Window.GetWindow(this) as MainWindow)?.RefreshInstanceManagerLockState();
    }

    private async void OnBackupFromDirectoryClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var owner = Window.GetWindow(this);
        var dialog = new OpenFolderDialog
        {
            Title = Loc.T("选择原版游戏目录"),
            Multiselect = false
        };

        if (dialog.ShowDialog(owner) != true) return;

        var source = dialog.FolderName;
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
        {
            ShowNotice(Loc.F("所选目录不存在：{0}", source), true);
            return;
        }

        var detected = GameLocator.DetectKind(source);
        GameKind kind;
        string? otherId = null;
        string? otherName = null;

        if (detected is GameKind detectedKind)
        {
            var choice = ChoiceWindow.Ask(owner, Loc.T("选择原版类型"),
                Loc.F("将把这个目录作为「{0}」原版备份：\n{1}", GameKinds.DisplayName(detectedKind), source),
                Loc.F("备份位置：\n{0}", BackupService.OriginalBackupPathOf(detectedKind)),
                new ChoiceOption(Loc.T("开始备份"), "backup", ButtonTone.Solid),
                new ChoiceOption(Loc.T("更改类型…"), "change"),
                new ChoiceOption(Loc.T("取消"), "cancel"));

            if (choice is null || choice == "cancel") return;

            if (choice == "change")
            {
                var picked = AskKind(owner, source, out otherId, out otherName);
                if (picked is null) return;
                kind = picked.Value;
            }
            else
            {
                kind = detectedKind;
            }
        }
        else
        {
            var picked = AskKind(owner, source, out otherId, out otherName);
            if (picked is null) return;
            kind = picked.Value;
        }

        if (kind == GameKind.Other)
        {
            var folder = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            otherId ??= folder;
            otherName ??= folder;
        }

        var target = kind == GameKind.Other
            ? BackupService.OriginalBackupPathOf(GameKind.Other, otherId)
            : BackupService.OriginalBackupPathOf(kind);
        var overwrite = false;

        if (Directory.Exists(target))
        {
            var existing = ChoiceWindow.Ask(owner, Loc.T("原版备份已存在"),
                Loc.F("已存在「{0}」原版游戏备份：\n{1}", GameKinds.DisplayName(kind), target),
                Loc.T("原版备份是按包卸载、恢复原版状态的必要条件；覆盖会删除现有原版备份。"),
                new ChoiceOption(Loc.T("覆盖"), "overwrite", ButtonTone.Danger),
                new ChoiceOption(Loc.T("取消"), "cancel"));

            if (existing != "overwrite") return;
            overwrite = true;
        }

        _busy = true;
        BtnSelectBackup.IsEnabled = false;
        var progress = ProgressWindow.Open(owner, Loc.T("备份原版"), Loc.T("正在复制原版游戏文件…"));

        try
        {
            var outcome = await Task.Run(() =>
                BackupService.BackupOriginalFromDirectory(source, kind, overwrite, otherId, otherName,
                    progress.Sample, progress.Token));

            progress.Finish();

            if (outcome.Success) Notify(outcome.Message, Loc.T("原版备份完成"), MessageBoxImage.Information);
            ShowNotice(outcome.Message, !outcome.Success);

            await RefreshAsync();
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.T("备份原版失败"), ex);
            ShowNotice(Loc.F("备份原版失败：{0}", ex.Message), true);
        }
        finally
        {
            _busy = false;
            BtnSelectBackup.IsEnabled = true;
        }
    }

    private static GameKind? AskKind(Window? owner, string source, out string? otherId, out string? otherName)
    {
        otherId = null;
        otherName = null;

        var choice = ChoiceWindow.Ask(owner, Loc.T("选择原版类型"),
            Loc.F("未能自动识别这个目录的游戏类型：\n{0}", source),
            Loc.T("请选择它对应的原版类型。选择「其它红警 Mod」时会按目录名保存到 backup\\original\\Other 下。"),
            new ChoiceOption(Loc.T("心灵终结"), "mo", ButtonTone.Solid),
            new ChoiceOption(Loc.T("红警2原版"), "ra2"),
            new ChoiceOption(Loc.T("尤里的复仇"), "yr"),
            new ChoiceOption(Loc.T("其它红警 Mod"), "other"),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        return choice switch
        {
            "mo" => GameKind.MentalOmega,
            "ra2" => GameKind.OriginalRa2,
            "yr" => GameKind.YurisRevenge,
            "other" => GameKind.Other,
            _ => null
        };
    }

    private void OnDismissNoticeClick(object sender, RoutedEventArgs e) => BarNotice.Visibility = Visibility.Collapsed;

    private void ShowNotice(string text, bool isError)
    {
        if (BarNotice is null) return;

        LabNotice.Text = text;
        BarNotice.Visibility = Visibility.Visible;

        BarNotice.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, isError ? "Status.DangerSoft" : "Accent.Faint");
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
