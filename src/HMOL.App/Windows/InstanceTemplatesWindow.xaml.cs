using System.Windows;
using HMOL.App.Controls;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.App.Windows;

/// <summary>模板窗口里「目标实例」下拉框的一项。</summary>
public sealed class TemplateTargetOption
{
    public required GameInstance Instance { get; init; }

    public string Display => $"{Instance.Name} · {GameKinds.DisplayName(Instance.Kind)}";
}

/// <summary>模板列表里的一行。</summary>
public sealed class TemplateRow
{
    public required InstanceTemplate Template { get; init; }

    public string Name => Template.Name;

    public string Description => Template.Description;

    public string SourceLabel => Template.SourceLabel;

    public string KindText => GameKinds.DisplayName(Template.Kind);

    public string Summary { get; init; } = string.Empty;

    public Visibility DeleteVisibility => Template.BuiltIn ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>实例配置模板管理窗：查看、套用、保存、导出、导入与删除模板。</summary>
public partial class InstanceTemplatesWindow : Window
{
    public InstanceTemplatesWindow()
    {
        InitializeComponent();

        RefreshTargets();
        RefreshTemplates();
    }

    private void RefreshTargets()
    {
        if (CmbTarget is null) return;

        var previousId = (CmbTarget.SelectedItem as TemplateTargetOption)?.Instance.Id;
        var options = InstanceManager.All
            .Select(instance => new TemplateTargetOption { Instance = instance })
            .ToList();

        CmbTarget.ItemsSource = options;
        CmbTarget.SelectedItem =
            options.FirstOrDefault(option => string.Equals(option.Instance.Id, previousId, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault(option => ReferenceEquals(option.Instance, InstanceManager.Current))
            ?? options.FirstOrDefault();

        BtnSaveFromInstance.IsEnabled = options.Count > 0;
    }

    private void RefreshTemplates()
    {
        if (PanTemplates is null) return;

        var rows = InstanceTemplateService.All()
            .Select(template => new TemplateRow
            {
                Template = template,
                Summary = BuildSummary(template)
            })
            .ToList();

        PanTemplates.ItemsSource = rows;
    }

    private static string BuildSummary(InstanceTemplate template)
    {
        var parts = new List<string>
        {
            template.IsolationEnabled ? Loc.T("版本隔离：开") : Loc.T("版本隔离：关")
        };

        if (template.RunAsAdmin) parts.Add(Loc.T("管理员运行"));
        if (template.PreferHighPerformanceGpu) parts.Add(Loc.T("独显优先"));

        var priority = template.ProcessPriority;
        if (!string.IsNullOrWhiteSpace(priority) && !string.Equals(priority, "Normal", StringComparison.OrdinalIgnoreCase))
            parts.Add(Loc.F("进程优先级：{0}", priority));

        if (template.Tags.Count > 0)
            parts.Add(Loc.F("标签：{0}", string.Join("、", template.Tags)));

        return string.Join(" · ", parts);
    }

    private static string? ValidateTemplateName(string value)
    {
        var name = (value ?? string.Empty).Trim();

        if (name.Length == 0) return Loc.T("请填写模板名称。");
        if (name.Length > 40) return Loc.T("模板名称不能超过 40 个字符。");

        if (InstanceTemplateService.All().Any(template =>
                string.Equals(template.Name, name, StringComparison.OrdinalIgnoreCase)))
            return Loc.T("已有同名模板，请换一个名称。");

        return null;
    }

    private void OnSaveFromInstanceClick(object sender, RoutedEventArgs e)
    {
        if (CmbTarget?.SelectedItem is not TemplateTargetOption target) return;

        var instance = target.Instance;
        var name = TextInputWindow.Ask(this,
            Loc.T("保存为模板"),
            Loc.F("把实例「{0}」的配置保存为模板。", instance.Name),
            string.Empty,
            Loc.T("模板名称不能为空，也不能与现有模板重名。"),
            ValidateTemplateName);

        if (name is null) return;

        var result = InstanceTemplateService.CreateFromInstance(instance, name);

        if (!result.Success)
        {
            ChoiceWindow.Warn(this, Loc.T("保存为模板"), result.Message);
            return;
        }

        RefreshTemplates();
        ChoiceWindow.Info(this, Loc.T("保存为模板"), result.Message, Loc.T("之后可在新建实例时直接选择这个模板，或套用到已有实例。"));
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: TemplateRow row }) return;
        if (CmbTarget?.SelectedItem is not TemplateTargetOption target) return;

        var template = row.Template;
        var instance = target.Instance;

        var confirm = ChoiceWindow.Ask(this,
            Loc.T("套用模板"),
            Loc.F("把模板「{0}」套用到实例「{1}」？", template.Name, instance.Name),
            Loc.T("会更新实例的游戏类型、版本隔离开关与启动选项，并合并模板标签；不会修改实例名称、目录和已有备注。开启版本隔离时首次创建隔离目录可能需要一点时间。"),
            new ChoiceOption(Loc.T("套用"), "apply", ButtonTone.Solid),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (confirm != "apply") return;

        var progress = ProgressWindow.Open(this, Loc.T("套用模板"), Loc.T("正在套用模板…"), indeterminate: true, canCancel: false);

        InstanceResult result;

        try
        {
            var instanceId = instance.Id;
            var templateId = template.Id;

            result = await Task.Run(() =>
            {
                var freshInstance = InstanceManager.All.FirstOrDefault(item => item.Id == instanceId);
                var freshTemplate = InstanceTemplateService.Find(templateId);

                if (freshInstance is null || freshTemplate is null)
                    return new InstanceResult(false, Loc.T("实例或模板已不存在。"));

                return InstanceTemplateService.ApplyToInstance(freshTemplate, freshInstance);
            });
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.T("套用模板失败"), ex);
            ChoiceWindow.Warn(this, Loc.T("套用模板"), Loc.F("套用模板失败：{0}", ex.Message));
            return;
        }

        progress.Finish();

        if (result.Success)
        {
            RefreshTargets();
            RefreshTemplates();
            ChoiceWindow.Info(this, Loc.T("套用模板"), result.Message);
        }
        else
        {
            ChoiceWindow.Warn(this, Loc.T("套用模板"), result.Message);
        }
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: TemplateRow row }) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("导出模板"),
            FileName = $"{PathGuard.SanitizeFileName(row.Template.Name)}_template.json",
            DefaultExt = ".json",
            Filter = Loc.T("模板文件 (*.json)|*.json")
        };

        if (dialog.ShowDialog(this) != true) return;

        var (ok, message) = InstanceTemplateService.Export(row.Template, dialog.FileName);
        if (ok) ChoiceWindow.Info(this, Loc.T("导出模板"), message);
        else ChoiceWindow.Warn(this, Loc.T("导出模板"), message);
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("导入模板"),
            Filter = Loc.T("模板文件 (*.json)|*.json|所有文件 (*.*)|*.*"),
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true) return;

        var result = InstanceTemplateService.Import(dialog.FileName);

        if (result.Success)
        {
            RefreshTemplates();
            ChoiceWindow.Info(this, Loc.T("导入模板"), result.Message);
        }
        else
        {
            ChoiceWindow.Warn(this, Loc.T("导入模板"), result.Message);
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: TemplateRow row }) return;

        var confirm = ChoiceWindow.Ask(this,
            Loc.T("删除模板"),
            Loc.F("删除自定义模板「{0}」？", row.Template.Name),
            Loc.T("只删除模板本身，不会影响任何实例。"),
            new ChoiceOption(Loc.T("删除"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (confirm != "delete") return;

        var (ok, message) = InstanceTemplateService.Delete(row.Template.Id);

        if (ok) RefreshTemplates();
        else ChoiceWindow.Warn(this, Loc.T("删除模板"), message);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
