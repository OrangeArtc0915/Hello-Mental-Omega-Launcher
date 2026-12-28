using System.Windows;
using HMOL.Core.Instances;
using HMOL.Core.Launch;
using HMOL.Core.Localization;

namespace HMOL.App.Windows;

/// <summary>按实例保存的启动兼容性选项（管理员运行、独显优先、进程优先级）。</summary>
public partial class LaunchOptionsWindow : Window
{
    private readonly GameInstance _instance;

    public LaunchOptionsWindow(GameInstance instance)
    {
        InitializeComponent();
        _instance = instance;

        LabTitle.Text = Loc.F("启动选项 · {0}", instance.Name);

        ChkRunAsAdmin.IsChecked = instance.RunAsAdmin;
        ChkGpuPreference.IsChecked = instance.PreferHighPerformanceGpu;

        var options = new List<PriorityOption>
        {
            new(LaunchOptionsService.NormalizePriority("Normal"), Loc.T("普通")),
            new(LaunchOptionsService.NormalizePriority("AboveNormal"), Loc.T("高于正常")),
            new(LaunchOptionsService.NormalizePriority("High"), Loc.T("高")),
            new(LaunchOptionsService.NormalizePriority("BelowNormal"), Loc.T("低于正常"))
        };

        CmbPriority.ItemsSource = options;
        var current = LaunchOptionsService.NormalizePriority(instance.ProcessPriority);
        CmbPriority.SelectedItem = options.FirstOrDefault(item => item.Value == current) ?? options[0];
    }

    public sealed record PriorityOption(string Value, string Display);

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var priority = (CmbPriority.SelectedItem as PriorityOption)?.Value ?? "Normal";

        var result = InstanceManager.UpdateLaunchOptions(_instance.Id, ChkRunAsAdmin.IsChecked == true,
            ChkGpuPreference.IsChecked == true, priority);

        if (!result.Success)
        {
            MessageBox.Show(this, result.Message, Loc.T("启动选项"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}
