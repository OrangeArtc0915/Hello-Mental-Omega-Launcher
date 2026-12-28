using System.Windows;
using System.Windows.Controls;
using HMOL.App.Controls;
using HMOL.Core.Instances;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using HMOL.Core.Packages;

namespace HMOL.App.Windows;

/// <summary>包优先级与冲突文件窗口：调整生效顺序，并列出被多个已启用包同时改动的文件。</summary>
public partial class LayerPriorityWindow : Window
{
    private readonly GameInstance _instance;
    private List<LayerRow> _rows = [];

    private LayerPriorityWindow(GameInstance instance)
    {
        InitializeComponent();
        _instance = instance;
    }

    public static void Show(Window? owner, GameInstance instance)
    {
        var window = new LayerPriorityWindow(instance) { Owner = owner };
        window.Reload();
        window.ShowDialog();
    }

    public sealed class LayerRow
    {
        public required string Key { get; init; }

        public required string Name { get; init; }

        public required string Meta { get; init; }

        public required string OrderText { get; init; }

        public required bool CanMoveUp { get; init; }

        public required bool CanMoveDown { get; init; }
    }

    public sealed class ConflictRow
    {
        public required string Path { get; init; }

        public required string WinnerText { get; init; }

        public required string Detail { get; init; }
    }

    private void Reload()
    {
        IReadOnlyList<PackageLayer> layers;
        IReadOnlyList<LayerConflict> conflicts;

        try
        {
            layers = PackageLayerService.List(_instance);
            conflicts = PackageLayerService.FindConflicts(_instance);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("读取包优先级信息失败"), ex);
            Notify(Loc.F("读取包信息失败：{0}", ex.Message), MessageBoxImage.Warning);
            return;
        }

        var ordered = layers.OrderByDescending(layer => layer.Sequence).ToList();

        _rows = ordered.Select((layer, index) => new LayerRow
        {
            Key = PackageLayerService.KeyOfLayer(layer),
            Name = layer.PackageName,
            Meta = FormatMeta(layer),
            OrderText = (index + 1).ToString(),
            CanMoveUp = index > 0,
            CanMoveDown = index < ordered.Count - 1
        }).ToList();

        ListLayers.ItemsSource = _rows;
        LabNoLayers.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListLayers.Visibility = _rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        LabConflictsTitle.Text = conflicts.Count > 0
            ? Loc.F("冲突文件（{0}）", conflicts.Count)
            : Loc.T("冲突文件");

        var conflictRows = conflicts.Select(conflict => new ConflictRow
        {
            Path = conflict.Path,
            WinnerText = Loc.F("当前生效：{0}（优先级最高）", conflict.Winner.PackageName),
            Detail = Loc.F("涉及包：{0}", string.Join(Loc.T("、"), conflict.Layers.Select(item => item.PackageName)))
        }).ToList();

        ListConflicts.ItemsSource = conflictRows;
        LabNoConflicts.Visibility = conflictRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListConflicts.Visibility = conflictRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        LabSummary.Text = Loc.F("共 {0} 个包层，其中 {1} 个已启用；{2} 处文件冲突。",
            layers.Count, layers.Count(layer => layer.Enabled), conflicts.Count);
    }

    private static string FormatMeta(PackageLayer layer)
    {
        var type = PackageTypes.ParseOrNull(layer.PackageType);
        var typeName = type is null ? layer.PackageType : Loc.T(PackageTypes.Of(type.Value).DisplayName);
        var status = layer.Enabled ? Loc.T("已启用") : Loc.T("已禁用");
        return $"{typeName} · {status}";
    }

    private async void OnMoveUpClick(object sender, RoutedEventArgs e) => await MoveAsync(sender, -1);

    private async void OnMoveDownClick(object sender, RoutedEventArgs e) => await MoveAsync(sender, 1);

    private async Task MoveAsync(object sender, int delta)
    {
        if (sender is not FrameworkElement { Tag: LayerRow row }) return;

        var index = _rows.FindIndex(item => string.Equals(item.Key, row.Key, StringComparison.OrdinalIgnoreCase));
        var target = index + delta;

        if (index < 0 || target < 0 || target >= _rows.Count) return;

        var keys = _rows.Select(item => item.Key).ToList();
        (keys[index], keys[target]) = (keys[target], keys[index]);

        var progress = ProgressWindow.Open(this, Loc.T("调整包优先级"), Loc.T("正在同步冲突文件…"));
        LayerToggleOutcome outcome;

        try
        {
            outcome = await Task.Run(() =>
                PackageLayerService.ReorderByPriority(_instance, keys, progress.Sample, progress.Token));
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.T("调整包优先级失败"), ex);
            Notify(Loc.F("调整包优先级失败：{0}", ex.Message), MessageBoxImage.Warning);
            return;
        }

        progress.Finish();

        if (!outcome.Success)
        {
            Notify(outcome.Message, MessageBoxImage.Warning);
            return;
        }

        Reload();
    }

    private void Notify(string message, MessageBoxImage icon)
    {
        var choice = ChoiceWindow.Ask(this, Loc.T("包优先级与冲突"), message,
            Loc.T("调整会立即同步到当前隔离实例。"),
            new ChoiceOption(Loc.T("知道了"), "ok", ButtonTone.Solid));

        _ = choice;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
