using System.Windows;
using HMOL.Core.Localization;
using HMOL.Core.Packages;

namespace HMOL.App.Windows;

/// <summary>包层的改动文件清单：只读展示，标注每个文件相对原版是新增还是修改。</summary>
public partial class LayerFilesWindow : Window
{
    private LayerFilesWindow()
    {
        InitializeComponent();
    }

    /// <summary>清单里的一行。</summary>
    public sealed class ChangeRow
    {
        public required string Path { get; init; }

        public required string Badge { get; init; }
    }

    public static void Show(Window? owner, PackageLayer layer, IReadOnlyList<LayerChange> changes)
    {
        var window = new LayerFilesWindow { Owner = owner };
        window.Fill(layer, changes);
        window.ShowDialog();
    }

    private void Fill(PackageLayer layer, IReadOnlyList<LayerChange> changes)
    {
        Title = Loc.F("包改动：{0}", layer.PackageName);
        LabTitle.Text = Loc.F("包改动：{0}", layer.PackageName);

        var added = changes.Count(change => change.IsNew);
        var modified = changes.Count - added;

        LabSummary.Text = Loc.F("{0} · 共 {1} 个文件（新增 {2}，修改 {3}）",
            layer.Enabled ? Loc.T("已启用") : Loc.T("已禁用"), changes.Count, added, modified);

        if (changes.Count == 0)
        {
            LabEmpty.Text = Loc.T("这个包层没有记录任何改动文件。");
            LabEmpty.Visibility = Visibility.Visible;
            ListFiles.Visibility = Visibility.Collapsed;
            return;
        }

        ListFiles.ItemsSource = changes
            .Select(change => new ChangeRow
            {
                Path = change.Path,
                Badge = change.IsNew ? Loc.T("新增") : Loc.T("修改")
            })
            .ToList();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
