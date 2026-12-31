using System.IO;
using System.Windows;
using System.Windows.Controls;
using HMOL.App.Animation;
using HMOL.App.Controls;
using HMOL.App.Controls.Svg;
using HMOL.App.Services;
using HMOL.App.Windows;
using HMOL.Core.Backup;
using HMOL.Core.Games;
using HMOL.Core.Instances;
using HMOL.Core.IO;
using HMOL.Core.Logging;
using HMOL.Core.Packages;
using HMOL.Core.Localization;

namespace HMOL.App.Pages;

/// <summary>「可用包」列表里的一行。</summary>
public sealed class AvailableRowItem
{
    public AvailableRowItem(PackageEntry entry, bool isInstalled)
    {
        Entry = entry;
        IsInstalled = isInstalled;
    }

    public PackageEntry Entry { get; }

    public string Name => Entry.Name;

    public bool IsInstalled { get; }

    public string InstallText => IsInstalled ? Loc.T("更新") : Loc.T("安装");

    public string Detail
    {
        get
        {
            var size = BackupService.FormatSize(Entry.SizeBytes);
            var kind = Entry.IsDirectory ? Loc.T("文件夹") : Entry.IsArchive ? Loc.T("压缩包") : Loc.T("文件");

            return $"{kind} · {size}";
        }
    }
}

/// <summary>「已安装」列表里的一行。隔离实例还带包层状态，可单独启用/禁用。</summary>
public sealed class InstalledRowItem
{
    public InstalledRowItem(string name, PackageEntry? entry, PackageLayer? layer = null)
    {
        Name = name;
        Entry = entry;
        Layer = layer;
    }

    public string Name { get; }

    public PackageEntry? Entry { get; }

    /// <summary>隔离实例里的包层；非隔离实例或没有记录的旧包为 null。</summary>
    public PackageLayer? Layer { get; }

    public bool HasLayer => Layer is not null;

    public bool IsEnabled => Layer?.Enabled ?? true;

    public string ToggleText => IsEnabled ? Loc.T("禁用") : Loc.T("启用");

    /// <summary>启用是可执行的主操作，用实心强调色突出；禁用用描边按钮，避免与危险操作混淆。</summary>
    public ButtonTone ToggleTone => IsEnabled ? ButtonTone.Outline : ButtonTone.Solid;

    public string StatusText => Layer is null
        ? Loc.T("已安装")
        : IsEnabled ? Loc.T("已启用") : Loc.T("已禁用");

    public string Detail
    {
        get
        {
            if (Entry is null)
            {
                return Layer is { Enabled: false }
                    ? Loc.T("已禁用 · 包目录里已找不到源文件，启用前需重新导入")
                    : Loc.T("包目录里已找不到源文件，仍可按记录卸载");
            }

            return Layer is { Enabled: false }
                ? Loc.F("已禁用 · 来源：{0}", Entry.FullPath)
                : Loc.F("来源：{0}", Entry.FullPath);
        }
    }
}

/// <summary>
/// 包管理页：四类包的可用 / 已安装列表、导入与移除包、安装（含冲突处理）与卸载。
/// 安装卸载全部交给 <see cref="PackageInstaller"/>，界面只负责确认、进度与取消。
/// </summary>
public partial class PagePackages : LauncherPage
{
    /// <summary>本页动画：键统一带 <c>pkg:</c> 前缀，离开页面时一次收干净。</summary>
    private readonly PageAnimator _anim = new("pkg:");

    private readonly OutlineButton[] _tabs;

    private PackageType _type = PackageType.Ini;
    private bool _subscribed;

    /// <summary>最近一次列出的可用包与已安装名，筛选时直接在这份数据上过滤，不重扫磁盘。</summary>
    private IReadOnlyList<PackageEntry> _entries = [];
    private IReadOnlyList<string> _installedNames = [];
    private IReadOnlyList<PackageLayer> _layers = [];
    private IReadOnlyList<PackagePreset> _presets = [];
    private IReadOnlyList<LayerConflict> _conflicts = [];

    /// <summary>包名筛选关键词（空串表示不过滤）。</summary>
    private string _filter = string.Empty;

    public PagePackages()
    {
        InitializeComponent();

        _tabs = [BtnTabIni, BtnTabMap, BtnTabMission, BtnTabPlugin];

        // 分段控件的文案取自 Core 的分类定义，界面里不重复写一遍
        for (var i = 0; i < _tabs.Length; i++)
            _tabs[i].Content = PackageTypes.Of(PackageTypes.All[i]).DisplayName + Loc.T(" 包");

        // 入场计划：页头 → 实例条与页签 → 两个列表卡（自上而下，组内 40ms 一档，总时长 < 500ms）
        _anim.Group(0, HeaderPackages);
        _anim.Group(40, PanInstanceStrip, PanTypeTabs);
        _anim.Group(120, CardAvailable, CardInstalled);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        SwitchTab(0);
    }

    public override void OnEnter()
    {
        RefreshAll();
        _anim.Play();
    }

    /// <summary>离开页面：把带 <c>pkg:</c> 前缀的动画全部收干净。</summary>
    public override void OnLeave() => _anim.Stop();

    /// <summary>本页自己管入场动画（见 <see cref="PageAnimator"/>）。</summary>
    public override bool HandlesEnterAnimation => true;

    /// <summary>刷新本页内容（不带动画：实例变化时只换数据，不重播入场）。</summary>
    private void RefreshAll()
    {
        UpdateInstanceStrip();
        _ = RefreshAsync();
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

    // ————— 分类切换 —————
    public override int SubViewCount => _tabs.Length;

    public override void SelectSubView(int index) => SwitchTab(index);

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!int.TryParse(tag, out var index)) return;

        SwitchTab(index);
    }

    private void SwitchTab(int index)
    {
        var clamped = Math.Clamp(index, 0, PackageTypes.All.Count - 1);

        _type = PackageTypes.All[clamped];

        for (var i = 0; i < _tabs.Length; i++)
            _tabs[i].Tone = i == clamped ? ButtonTone.Solid : ButtonTone.Outline;

        var spec = PackageTypes.Of(_type);
        LabTypeHint.Text = Loc.F("包目录：{0}\n允许的扩展名：{1}", PackageTypes.DirectoryOf(_type), string.Join(Loc.T("、"), spec.Extensions))
                           + "\n" + TypePolicyHint(_type);

        UpdateInstanceStrip();
        _ = RefreshAsync();
    }

    /// <summary>
    /// 各类包的内容规范：只做文字提示，不扫描包内文件（对应 MO 官方许可里
    /// 「不要打包或再分发 MO 原始资产、不要含受版权保护的音乐」这两条口径）。
    /// 属性而非静态字段：随界面语言变化。
    /// </summary>
    private static string TypePolicyHint(PackageType type) => type switch
    {
        PackageType.Plugin => Loc.T("内容规范：请勿包含受版权保护的音乐（如原版红警 2 / 尤里的复仇原声）。"),
        PackageType.Ini => Loc.T("内容规范：请只放增量内容，不要打包整份 rulesmo.ini / artmo.ini 等 MO 原始文件。"),
        PackageType.Map => Loc.T("内容规范：请勿打包 MO 官方地图；自制地图分享不受影响。"),
        _ => Loc.T("内容规范：请勿打包 MO 官方任务；自制任务分享不受影响。")
    };

    /// <summary>安装确认里的免责声明。属性而非常量：随界面语言变化。</summary>
    private static string InstallDisclaimer
        => Loc.T("安装第三方包属于对游戏副本的自行改动，风险自担；通过本启动器安装的内容，MO 官方不提供支持。");

    private void UpdateInstanceStrip()
    {
        if (LabInstance is null) return;

        var instance = InstanceManager.Current;

        LabInstance.Text = instance is null
            ? Loc.T("当前没有游戏实例：安装 / 卸载需要先在「游戏实例」页创建一个实例并设为当前实例。")
            : Loc.F("当前实例：{0}", instance.Name);
        LabInstancePath.Text = instance?.EffectiveGameDir ?? string.Empty;
    }

    // ————— 刷新 —————
    private async Task RefreshAsync()
    {
        if (PanAvailable is null) return;

        var type = _type;

        IReadOnlyList<PackageEntry> entries;
        try
        {
            // 列举可用包（含递归统计体积）可能很慢，放后台
            entries = await Task.Run(() => PackageLibrary.List(type));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("列举包失败：{0}", PackageTypes.DirectoryOf(type)), ex);
            ShowNotice(Loc.F("读取包目录失败：{0}", ex.Message), true);
            return;
        }

        // 等待期间用户可能切了分类，结果作废
        if (type != _type) return;

        var instance = InstanceManager.Current;

        _entries = entries;
        _installedNames = instance?.InstalledOf(type) ?? [];

        IReadOnlyList<PackageLayer> layers = [];
        IReadOnlyList<PackagePreset> presets = [];
        IReadOnlyList<LayerConflict> conflicts = [];

        if (instance is { IsolationEnabled: true })
        {
            try
            {
                layers = await Task.Run(() => PackageLayerService.List(instance, type));
                presets = await Task.Run(() => PackagePresetService.List(instance));
                conflicts = await Task.Run(() => PackageLayerService.FindConflicts(instance));
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("读取包层记录失败：{0}", ex.Message));
            }
        }

        if (type != _type) return;

        _layers = layers;
        _presets = presets;
        _conflicts = conflicts;

        UpdateLayerTools(instance);
        ApplyFilter();
    }

    private void UpdateLayerTools(GameInstance? instance)
    {
        if (PanLayerTools is null) return;

        var isolated = instance is { IsolationEnabled: true };
        PanLayerTools.Visibility = isolated ? Visibility.Visible : Visibility.Collapsed;
        if (!isolated) return;

        var selected = CmbPresets.SelectedItem as string;
        var names = _presets.Select(preset => preset.Name).ToList();

        CmbPresets.ItemsSource = names;

        if (!string.IsNullOrEmpty(selected) && names.Contains(selected, StringComparer.OrdinalIgnoreCase))
            CmbPresets.SelectedItem = names.First(item => string.Equals(item, selected, StringComparison.OrdinalIgnoreCase));
        else if (names.Count > 0)
            CmbPresets.SelectedIndex = 0;

        BtnConflicts.Content = _conflicts.Count > 0
            ? Loc.F("冲突 / 优先级（{0}）", _conflicts.Count)
            : Loc.T("优先级设置");
    }

    /// <summary>按当前关键词就地过滤两个列表（不重新读目录）。</summary>
    private void ApplyFilter()
    {
        if (PanAvailable is null) return;

        var installedSet = new HashSet<string>(_installedNames, StringComparer.OrdinalIgnoreCase);

        var packages = _entries
            .Where(Matches)
            .Select(entry => new AvailableRowItem(entry, installedSet.Contains(entry.Name)))
            .ToList();

        PanAvailable.ItemsSource = packages;
        PanAvailableEmpty.Visibility = packages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LabAvailableEmpty.Text = _filter.Length > 0 && _entries.Count > 0
            ? Loc.F("没有名称包含「{0}」的包。", _filter)
            : Loc.T("这个分类下还没有可用的包");

        var current = InstanceManager.Current;
        var isolated = current is { IsolationEnabled: true };

        var installed = _installedNames
            .Where(Matches)
            .Select(name =>
            {
                var entry = _entries.FirstOrDefault(item =>
                    string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                PackageLayer? layer = null;

                if (isolated)
                {
                    layer = _layers.FirstOrDefault(item =>
                                string.Equals(item.PackageName, name, StringComparison.OrdinalIgnoreCase))
                            ?? _layers.FirstOrDefault(item =>
                                string.Equals(Path.GetFileNameWithoutExtension(item.PackageName), name,
                                    StringComparison.OrdinalIgnoreCase));
                }

                return new InstalledRowItem(name, entry, layer);
            })
            .ToList();

        PanInstalled.ItemsSource = installed;
        PanInstalledEmpty.Visibility = installed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LabInstalledEmpty.Text = _filter.Length > 0 && _installedNames.Count > 0
            ? Loc.F("没有名称包含「{0}」的已安装包。", _filter)
            : Loc.T("当前实例还没有安装这个分类的包");
    }

    private bool Matches(PackageEntry entry) => Matches(entry.Name);

    private bool Matches(string name)
        => _filter.Length == 0 || name.Contains(_filter, StringComparison.OrdinalIgnoreCase);

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        var text = TxtFilter.Text.Trim();

        if (string.Equals(text, _filter, StringComparison.Ordinal)) return;

        _filter = text;
        ApplyFilter();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    // ————— 包组合方案 / 冲突与优先级 —————

    private async void OnApplyPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { IsEnabled: false }) return;

        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var name = CmbPresets.SelectedItem as string;
        var preset = _presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));

        if (preset is null)
        {
            ShowNotice(Loc.T("请先在下拉框里选择一个方案。"), true);
            return;
        }

        var owner = Window.GetWindow(this);
        var progress = ProgressWindow.Open(owner, Loc.T("应用方案"), Loc.F("正在应用方案「{0}」…", preset.Name));
        PresetApplyOutcome outcome;

        try
        {
            outcome = await Task.Run(() => PackagePresetService.Apply(instance, preset, progress.Sample, progress.Token));
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("应用包组合方案失败：{0}", preset.Name), ex);
            ShowNotice(Loc.F("应用方案失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();
        ShowNotice(outcome.Message, !outcome.Success);
        Notify(outcome.Message, Loc.T("包组合方案"), outcome.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        await RefreshAsync();
    }

    private async void OnSavePresetClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var owner = Window.GetWindow(this);
        var initial = CmbPresets.SelectedItem as string ?? string.Empty;

        var name = TextInputWindow.Ask(owner, Loc.T("保存包组合方案"),
            Loc.T("给当前启用的包状态起个名字。之后选择这个方案就能一键切换相同的启用组合（同名会覆盖）。"),
            initialValue: initial,
            hint: Loc.T("方案只记录每个包是启用还是禁用，不复制包文件。"),
            validate: value =>
            {
                if (value.Trim().Length == 0) return Loc.T("方案名称不能为空。");
                if (value.Trim().Length > 40) return Loc.T("方案名称最多 40 个字符。");
                return null;
            });

        if (name is null) return;

        var (ok, message) = PackagePresetService.SaveCurrent(instance, name);
        ShowNotice(message, !ok);
        if (!ok) Notify(message, Loc.T("保存包组合方案"), MessageBoxImage.Warning);

        await RefreshAsync();

        if (ok)
        {
            var items = (CmbPresets.ItemsSource as IEnumerable<string>)?.ToList() ?? [];
            CmbPresets.SelectedItem = items.FirstOrDefault(item =>
                string.Equals(item, name.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    private async void OnDeletePresetClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var name = CmbPresets.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(name)) return;

        var owner = Window.GetWindow(this);
        var answer = ChoiceWindow.Ask(owner, Loc.T("删除包组合方案"),
            Loc.F("删除方案「{0}」？", name),
            Loc.T("只删除保存的方案，不会改变当前各包的启用状态。"),
            new ChoiceOption(Loc.T("删除方案"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (answer != "delete") return;

        var (ok, message) = PackagePresetService.Delete(instance, name);
        ShowNotice(message, !ok);
        if (!ok) Notify(message, Loc.T("删除包组合方案"), MessageBoxImage.Warning);

        await RefreshAsync();
    }

    private async void OnShowConflictsClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        LayerPriorityWindow.Show(Window.GetWindow(this), instance);
        await RefreshAsync();
    }

    // ————— 全部启用 / 全部禁用 —————

    private async void OnEnableAllLayersClick(object sender, RoutedEventArgs e) => await ToggleAllLayersAsync(true);

    private async void OnDisableAllLayersClick(object sender, RoutedEventArgs e) => await ToggleAllLayersAsync(false);

    private async Task ToggleAllLayersAsync(bool enable)
    {
        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var owner = Window.GetWindow(this);
        var title = enable ? Loc.T("全部启用包") : Loc.T("全部禁用包");
        var message = enable ? Loc.T("启用当前实例的全部包？") : Loc.T("禁用当前实例的全部包？");
        var detail = enable
            ? Loc.T("会按安装顺序逐个启用；多个包修改同一文件时仍由优先级最高的包生效。")
            : Loc.T("禁用后这些包的改动不会对当前实例生效，可随时重新启用。");

        var confirm = ChoiceWindow.Ask(owner, title, message, detail,
            new ChoiceOption(enable ? Loc.T("全部启用") : Loc.T("全部禁用"), "go",
                enable ? ButtonTone.Solid : ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (confirm != "go") return;

        var progress = ProgressWindow.Open(owner, title, Loc.T("正在切换包状态…"));
        PresetApplyOutcome outcome;

        try
        {
            outcome = await Task.Run(() => PackagePresetService.SetAllLayers(instance, enable, progress.Sample, progress.Token));
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("批量切换包状态失败：{0}", title), ex);
            ShowNotice(Loc.F("操作失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();
        ShowNotice(outcome.Message, !outcome.Success);
        Notify(outcome.Message, title, outcome.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        await RefreshAsync();
    }

    // ————— 方案导出 / 导入 —————

    private async void OnExportPresetsClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var owner = Window.GetWindow(this);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("导出方案"),
            FileName = $"{instance.Name}_package_presets.json",
            DefaultExt = ".json",
            Filter = Loc.T("方案文件 (*.json)|*.json")
        };

        if (dialog.ShowDialog(owner) != true) return;

        var (ok, message) = await Task.Run(() => PackagePresetService.ExportAll(instance, dialog.FileName));
        ShowNotice(message, !ok);
        Notify(message, Loc.T("导出方案"), ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void OnImportPresetsClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var owner = Window.GetWindow(this);
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("导入方案"),
            Filter = Loc.T("方案文件 (*.json)|*.json|所有文件 (*.*)|*.*"),
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(owner) != true) return;

        var confirm = ChoiceWindow.Ask(owner, Loc.T("导入方案"),
            Loc.T("从 JSON 文件导入包组合方案？"),
            Loc.T("同名方案会被文件里的版本覆盖；只导入方案，不会立即改变当前包的启用状态。"),
            new ChoiceOption(Loc.T("导入"), "import", ButtonTone.Solid),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (confirm != "import") return;

        (bool Success, int Imported, int Skipped, string Message) result;
        try
        {
            result = await Task.Run(() => PackagePresetService.ImportAll(instance, dialog.FileName));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("导入包组合方案失败：{0}", dialog.FileName), ex);
            ShowNotice(Loc.F("导入包组合方案失败：{0}", ex.Message), true);
            return;
        }

        ShowNotice(result.Message, !result.Success);
        Notify(result.Message, Loc.T("导入方案"), result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);

        await RefreshAsync();
    }

    // ————— 方案分享码 —————

    private void OnCopyPresetShareClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var owner = Window.GetWindow(this);
        var name = CmbPresets.SelectedItem as string;

        if (string.IsNullOrWhiteSpace(name))
        {
            ShowNotice(Loc.T("请先在上面的下拉框里选择一个包组合方案。"), true);
            return;
        }

        var preset = _presets.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));

        if (preset is null)
        {
            ShowNotice(Loc.F("找不到方案「{0}」。", name), true);
            return;
        }

        var code = PackagePresetService.EncodeShare(preset);
        ShareCodeWindow.Show(owner, Loc.T("包组合方案分享码"),
            Loc.F("把下面的分享码发给对方，对方在包管理里点「导入分享码」粘贴即可导入方案「{0}」：", preset.Name),
            code,
            Loc.T("分享码只包含方案名称与启用清单，不包含包文件。"));
    }

    private async void OnImportPresetShareClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var owner = Window.GetWindow(this);

        var text = ShareInputWindow.Ask(owner, Loc.T("导入包组合方案分享码"),
            Loc.T("把对方发来的包组合方案分享码粘贴到下面："),
            Loc.T("同名方案会被覆盖；只导入方案，不会立即改变当前包的启用状态。"),
            raw => PackagePresetService.TryDecodeShare(raw, out _, out var error) ? error : null);

        if (text is null) return;

        if (!PackagePresetService.TryDecodeShare(text, out var preset, out var error) || preset is null)
        {
            ShowNotice(error, true);
            ChoiceWindow.Warn(owner, Loc.T("导入方案"), error);
            return;
        }

        var confirm = ChoiceWindow.Ask(owner, Loc.T("导入方案"),
            Loc.F("导入包组合方案「{0}」？", preset.Name),
            Loc.F("方案包含 {0} 个启用项。同名方案会被覆盖；只导入方案，不会立即改变当前包的启用状态。", preset.EnabledKeys.Count),
            new ChoiceOption(Loc.T("导入"), "import", ButtonTone.Solid),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (confirm != "import") return;

        (bool Success, int Imported, int Skipped, string Message) result;

        try
        {
            result = await Task.Run(() => PackagePresetService.ImportShareCode(instance, text));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("导入包组合方案分享码失败"), ex);
            ShowNotice(Loc.F("导入包组合方案失败：{0}", ex.Message), true);
            return;
        }

        ShowNotice(result.Message, !result.Success);
        Notify(result.Message, Loc.T("导入方案"), result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);

        await RefreshAsync();
    }

    // ————— 拖拽 / 批量导入 —————

    private void OnPageDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnPageDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;

        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;

        await ImportFilesAsync(paths);
    }

    private async Task ImportFilesAsync(IEnumerable<string> paths)
    {
        var owner = Window.GetWindow(this);
        var fallbackType = _type;
        var resolved = new List<(string Path, PackageType Type)>();

        foreach (var raw in paths)
        {
            if (!File.Exists(raw)) continue;

            var type = ResolveImportType(raw, fallbackType);
            resolved.Add((raw, type));
        }

        if (resolved.Count == 0)
        {
            Notify(Loc.T("没有找到可导入的包文件。"), Loc.T("导入包"), MessageBoxImage.Warning);
            return;
        }

        // 一次性确认同名覆盖，避免每个文件都弹一次
        var conflicts = resolved
            .Where(item => File.Exists(Path.Combine(PackageTypes.DirectoryOf(item.Type), Path.GetFileName(item.Path))))
            .Select(item => item.Path)
            .ToList();

        var overwrite = false;

        if (conflicts.Count > 0)
        {
            var sample = string.Join("\n", conflicts.Take(8).Select(Path.GetFileName));
            if (conflicts.Count > 8) sample += Loc.F("\n… 另外 {0} 个", conflicts.Count - 8);

            var choice = ChoiceWindow.Ask(owner, Loc.T("包目录已存在同名文件"),
                Loc.F("有 {0} 个同名文件已经在包目录里：", conflicts.Count),
                sample + "\n\n" + Loc.T("覆盖会替换包目录里的同名文件；不覆盖则跳过这些文件。"),
                new ChoiceOption(Loc.T("覆盖同名"), "overwrite", ButtonTone.Danger),
                new ChoiceOption(Loc.T("跳过同名"), "skip"),
                new ChoiceOption(Loc.T("取消"), "cancel"));

            if (choice is null || choice == "cancel") return;
            overwrite = choice == "overwrite";
        }

        var progress = ProgressWindow.Open(owner, Loc.T("导入包"),
            Loc.F("正在导入 {0} 个包…", resolved.Count), indeterminate: true, canCancel: false);

        int imported = 0, skipped = 0, failed = 0;
        var failures = new List<string>();

        try
        {
            var results = await Task.Run(() =>
            {
                var list = new List<(string Name, bool Ok, string Message)>();

                foreach (var (path, type) in resolved)
                {
                    var target = Path.Combine(PackageTypes.DirectoryOf(type), Path.GetFileName(path));

                    if (File.Exists(target) && !overwrite)
                    {
                        list.Add((Path.GetFileName(path), false, "skip"));
                        continue;
                    }

                    var ok = PackageLibrary.Import(type, path, overwrite: true, out var message);
                    list.Add((Path.GetFileName(path), ok, message));
                }

                return list;
            });

            foreach (var result in results)
            {
                if (result.Ok) imported++;
                else if (result.Message == "skip") skipped++;
                else
                {
                    failed++;
                    failures.Add(Loc.F("{0}：{1}", result.Name, result.Message));
                }
            }
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.T("批量导入包失败"), ex);
            Notify(Loc.F("导入包失败：{0}", ex.Message), Loc.T("导入包"), MessageBoxImage.Warning);
            return;
        }

        progress.Finish();

        var summary = Loc.F("已导入 {0} 个包", imported);
        if (skipped > 0) summary += Loc.F("，跳过 {0} 个同名", skipped);
        if (failed > 0) summary += Loc.F("，失败 {0} 个", failed);
        if (failures.Count > 0) summary += "\n" + string.Join("\n", failures.Take(5));

        ShowNotice(summary, failed > 0);
        if (failed > 0 || imported == 0) Notify(summary, Loc.T("导入包"), MessageBoxImage.Warning);

        await RefreshAsync();
    }

    private static PackageType ResolveImportType(string file, PackageType fallback)
    {
        var extension = Path.GetExtension(file);

        if (!string.IsNullOrEmpty(extension) && PackageTypes.IsArchiveExtension(extension))
        {
            // 压缩包看不出分类，按当前所在分类导入；地图压缩包仍可由用户切到地图页再拖
            return fallback;
        }

        var matches = PackageTypes.All
            .Where(type => PackageTypes.Of(type).Extensions
                .Any(item => string.Equals(item, extension, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (matches.Contains(fallback)) return fallback;
        return matches.Count > 0 ? matches[0] : fallback;
    }

    // ————— 包层：启用 / 禁用 / 改动文件 —————
    private async void OnToggleLayerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: InstalledRowItem row } || row.Layer is null) return;

        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var owner = Window.GetWindow(this);
        var type = _type;
        var layerName = row.Layer.PackageName;
        var enable = !row.IsEnabled;
        var action = enable ? Loc.T("启用包") : Loc.T("禁用包");

        var progress = ProgressWindow.Open(owner, action,
            enable ? Loc.F("正在启用「{0}」…", row.Name) : Loc.F("正在禁用「{0}」…", row.Name));

        LayerToggleOutcome outcome;

        try
        {
            outcome = await Task.Run(() =>
                PackageLayerService.SetEnabled(instance, type, layerName, enable, progress.Sample, progress.Token));
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("切换包层状态失败：{0}", row.Name), ex);
            ShowNotice(Loc.F("切换包状态失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();

        ShowNotice(outcome.Message, !outcome.Success);
        Notify(outcome.Message, action, outcome.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);

        await RefreshAsync();
    }

    private async void OnShowLayerFilesClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: InstalledRowItem row } || row.Layer is null) return;

        var instance = InstanceManager.Current;
        if (instance is null || !instance.IsolationEnabled) return;

        var layer = row.Layer;
        IReadOnlyList<LayerChange> changes;

        try
        {
            // 改动清单要逐个文件检查原版是否存在，包文件多时放后台，避免点一下卡住界面
            changes = await Task.Run(() => PackageLayerService.ListChanges(instance, layer));
        }
        catch (Exception ex)
        {
            ShowNotice(Loc.F("读取包改动文件失败：{0}", ex.Message), true);
            return;
        }

        LayerFilesWindow.Show(Window.GetWindow(this), layer, changes);
    }

    private void OnManageInstanceClick(object sender, RoutedEventArgs e)
        => (Window.GetWindow(this) as MainWindow)?.OpenInstanceManager(0);

    private void OnOpenPackageDirClick(object sender, RoutedEventArgs e)
    {
        var directory = PackageTypes.DirectoryOf(_type);

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex)
        {
            Notify(Loc.F("包目录不可用：{0}", ex.Message), Loc.T("打开包目录"), MessageBoxImage.Warning);
            return;
        }

        ShellHelper.OpenFolder(directory);
    }

    // ————— 导入 / 移除包 —————
    private async void OnImportPackageClick(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var type = _type;
        var pattern = string.Join(";", PackageTypes.Of(type).Extensions.Select(extension => "*" + extension));

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.F("导入{0}包", PackageTypes.Of(type).DisplayName),
            Filter = Loc.F("允许的包文件 ({0})|{1}|所有文件 (*.*)|*.*", pattern, pattern),
            CheckFileExists = true,
            Multiselect = true
        };

        var confirmed = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        if (confirmed != true) return;

        await ImportFilesAsync(dialog.FileNames);
    }

    private void OnRemovePackageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AvailableRowItem row }) return;

        var owner = Window.GetWindow(this);
        var entry = row.Entry;
        var inUse = PackageLibrary.InUseBy(_type, entry.Name);

        var detail = inUse.Count > 0
            ? Loc.F("该包已被这些实例记为已安装：{0}。\n移除只删除包目录里的源文件，不会动已装进游戏目录的内容，但之后无法再用它执行安装 / 卸载。", string.Join(Loc.T("、"), inUse))
            : Loc.T("移除只删除包目录里的源文件，不影响已装进游戏目录的内容。");

        var choice = ChoiceWindow.Ask(owner, Loc.T("移除包"),
            Loc.F("从包目录移除「{0}」？", entry.Name),
            detail,
            new ChoiceOption(Loc.T("移除"), "remove", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice != "remove") return;

        var ok = PackageLibrary.Remove(_type, entry.Name, out var message);
        ShowNotice(message, !ok);
        if (!ok) Notify(message, Loc.T("移除包"), MessageBoxImage.Warning);

        _ = RefreshAsync();
    }

    // ————— 安装 —————

    /// <summary>只读预览包内容：不安装、不写盘，只列出会落进游戏目录的文件。</summary>
    private async void OnPreviewPackageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AvailableRowItem row }) return;

        var instance = InstanceManager.Current;
        if (instance is null)
        {
            ShowNotice(Loc.T("请先在「游戏实例」或「实例管理」里创建并选择一个实例。"), true);
            return;
        }

        var type = _type;
        var owner = Window.GetWindow(this);

        PackagePreview preview;
        try
        {
            preview = await Task.Run(() => PackageInstaller.Preview(instance, type, row.Entry.Name));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("生成安装预览失败：{0}（{1}）", row.Entry.Name, ex.Message));
            preview = new PackagePreview(row.Entry.Name, string.Empty, 0, 0, [],
                Loc.F("生成安装预览失败：{0}", ex.Message));
        }

        PackagePreviewWindow.Show(owner, preview);
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AvailableRowItem row }) return;

        var instance = InstanceManager.Current;
        if (instance is null)
        {
            ShowNotice(Loc.T("请先在「游戏实例」页创建并选择一个实例。"), true);
            return;
        }

        if (instance.IsolationEnabled && !IsolationService.EnsureProfile(instance, out var isolationError))
        {
            ShowNotice(Loc.F("当前实例的隔离目录不可用：{0}", isolationError), true);
            return;
        }

        if (!Directory.Exists(instance.EffectiveGameDir))
        {
            ShowNotice(Loc.F("当前实例的游戏目录不可用：{0}", instance.EffectiveGameDir), true);
            return;
        }

        var owner = Window.GetWindow(this);
        var type = _type;
        var entry = row.Entry;

        PackageTarget target;
        try
        {
            target = PackageInstaller.Describe(instance, type, entry.Name);
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("解析安装目标失败：{0}", entry.Name), ex);
            ShowNotice(Loc.F("解析安装目标失败：{0}", ex.Message), true);
            return;
        }

        var kind = entry.IsDirectory ? Loc.T("文件夹") : entry.IsArchive ? Loc.T("压缩包") : Loc.T("文件");
        var message = Loc.F("即将安装{0}：\n{1}\n\n到实例「{2}」：\n{3}", kind, entry.Name, instance.Name, target.TargetDirectory);

        // 先给一份文件清单：会写哪些文件、哪些会覆盖现有的，确认后才进入原来的安装流程
        PackagePreview preview;
        try
        {
            preview = await Task.Run(() => PackageInstaller.Preview(instance, type, entry.Name));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("生成安装预览失败：{0}（{1}）", entry.Name, ex.Message));
            preview = new PackagePreview(entry.Name, target.TargetDirectory, 0, 0, [], null);
        }

        if (!PackagePreviewWindow.Ask(owner, preview)) return;

        var policy = CopyConflictPolicy.Overwrite;

        if (Directory.Exists(target.TargetDirectory) && !target.MergeIntoRoot && Directory.Exists(target.SourcePath))
        {
            // 目录形式的包会落到「游戏目录\包名」，可能整体替换已有目录，先按 Core 的能力扫一遍文件级冲突
            IReadOnlyList<string> conflicts;
            try
            {
                conflicts = PackageInstaller.ScanConflicts(target.SourcePath, target.TargetDirectory);
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("扫描安装冲突失败：{0}（{1}）", target.TargetDirectory, ex.Message));
                conflicts = [];
            }

            if (conflicts.Count == 0)
            {
                var choice = ChoiceWindow.Ask(owner, Loc.T("目标已存在"), message,
                    Loc.F("目标目录已存在：\n{0}\n\n未检测到文件级冲突，替换会先移走原目录再铺入新内容。", target.TargetDirectory)
                    + "\n\n" + InstallDisclaimer,
                    new ChoiceOption(Loc.T("替换"), "overwrite", ButtonTone.Danger),
                    new ChoiceOption(Loc.T("取消"), "cancel"));

                if (choice != "overwrite") return;
            }
            else
            {
                var sample = string.Join("\n", conflicts.Take(10).Select(item => "  • " + item));
                if (conflicts.Count > 10) sample += Loc.F("\n  … 另外 {0} 个", conflicts.Count - 10);

                var detail = $"{sample}\n\n" +
                             Loc.T("• 覆盖全部：用新包覆盖目标目录中的冲突文件\n") +
                             Loc.T("• 跳过已有：保留目标目录中的现有文件，只装入新文件\n") +
                             Loc.T("• 取消：中止本次安装") +
                             "\n\n" + InstallDisclaimer;

                var choice = ChoiceWindow.Ask(owner, Loc.T("检测到文件冲突"),
                    Loc.F("{0}\n\n与目标目录有 {1} 处文件冲突（最多统计 50 条）：", message, conflicts.Count),
                    detail,
                    new ChoiceOption(Loc.T("覆盖全部"), "overwrite", ButtonTone.Danger),
                    new ChoiceOption(Loc.T("跳过已有"), "skip"),
                    new ChoiceOption(Loc.T("取消"), "cancel"));

                if (choice is null || choice == "cancel") return;

                policy = choice == "skip" ? CopyConflictPolicy.SkipExisting : CopyConflictPolicy.Overwrite;
            }
        }
        else
        {
            var choice = ChoiceWindow.Ask(owner, Loc.T("确认安装"), message,
                Loc.T("同名文件会先备份为 .bak-<时间戳>，安装过程可取消。") + "\n\n" + InstallDisclaimer,
                new ChoiceOption(Loc.T("安装"), "install", ButtonTone.Solid),
                new ChoiceOption(Loc.T("取消"), "cancel"));

            if (choice != "install") return;
        }

        var name = entry.Name;
        var password = string.Empty;

        try
        {
            InstallOutcome outcome;

            while (true)
            {
                var progress = ProgressWindow.Open(owner, Loc.T("安装包"), Loc.F("正在安装「{0}」…", name));

                try
                {
                    var attemptPassword = password.Length == 0 ? null : password;

                    outcome = await Task.Run(() =>
                        PackageInstaller.Install(instance, type, name, policy, progress.Sample, progress.Token,
                            attemptPassword));
                }
                finally
                {
                    progress.Finish();
                }

                if (!outcome.NeedsPassword) break;

                // 加密压缩包：先要密码，密码不对就再问一次；取消则放弃安装
                var typed = TextInputWindow.Ask(
                    owner,
                    Loc.T("压缩包密码"),
                    password.Length == 0
                        ? Loc.F("「{0}」是加密压缩包，请输入解压密码：", name)
                        : Loc.F("密码不对，请重新输入「{0}」的密码：", name),
                    hint: Loc.T("密码只用于本次安装，不会被保存。"),
                    validate: value => value.Length == 0 ? Loc.T("密码不能为空。") : null,
                    password: true);

                if (typed is null)
                {
                    ShowNotice(Loc.T("已取消输入密码，安装未开始。"), false);
                    return;
                }

                password = typed;
            }

            ShowNotice(outcome.Message, !outcome.Success);
            Notify(outcome.Message, outcome.Success ? Loc.T("安装完成") : Loc.T("安装未完成"),
                outcome.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);

            await RefreshAsync();
        }
        catch (Exception ex)
        {
            Log.Error(Loc.F("安装包失败：{0}", entry.Name), ex);
            ShowNotice(Loc.F("安装失败：{0}", ex.Message), true);
        }
    }

    // ————— 卸载 —————
    private async void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: InstalledRowItem row }) return;

        var instance = InstanceManager.Current;
        if (instance is null)
        {
            ShowNotice(Loc.T("请先在「游戏实例」页创建并选择一个实例。"), true);
            return;
        }

        var owner = Window.GetWindow(this);
        var type = _type;
        var name = row.Name;

        // 隔离实例上的包走包层卸载：先禁用并还原它改过的文件，再清理记录
        if (instance.IsolationEnabled && row.HasLayer)
        {
            var layerMessage = Loc.T("卸载后，该包将不再对当前实例生效，并从「已安装」列表中移出，之后可重新安装。");

            var answer = ChoiceWindow.Ask(owner, Loc.T("卸载包"),
                Loc.F("卸载「{0}」（{1}包）", name, PackageTypes.Of(type).DisplayName), layerMessage,
                new ChoiceOption(Loc.T("卸载"), "uninstall", ButtonTone.Danger),
                new ChoiceOption(Loc.T("取消"), "cancel"));

            if (answer != "uninstall") return;

            var layerProgress = ProgressWindow.Open(owner, Loc.T("卸载包"), Loc.F("正在卸载「{0}」…", name));

            LayerToggleOutcome layerOutcome;

            try
            {
                layerOutcome = await Task.Run(() =>
                    PackageLayerService.Uninstall(instance, type, name, layerProgress.Sample, layerProgress.Token));
            }
            catch (Exception ex)
            {
                layerProgress.Finish();
                Log.Error(Loc.F("卸载包层失败：{0}", name), ex);
                ShowNotice(Loc.F("卸载包失败：{0}", ex.Message), true);
                return;
            }

            layerProgress.Finish();

            ShowNotice(layerOutcome.Message, !layerOutcome.Success);
            Notify(layerOutcome.Message, Loc.T("卸载"),
                layerOutcome.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);

            await RefreshAsync();
            return;
        }

        // 单个 .map 文件不需要原版备份；其余包优先按记录选择性卸载，没有记录时只能全量恢复
        var mapFileOnly = type == PackageType.Map && !PackageTypes.IsArchiveExtension(Path.GetExtension(name));
        var hasRecord = HasInstallRecord(instance, type, name);
        var originalBackupPath = BackupService.OriginalBackupPathOf(instance);
        var hasOriginalBackup = Directory.Exists(originalBackupPath);
        var kindName = GameKinds.DisplayName(instance.Kind);

        // 游戏目录里的 .bak-<时间戳> 备份可能成千上万，扫全盘不能压在主线程上，先到后台扫一遍
        IReadOnlyList<PackageInstaller.RevertPoint> revertPoints;
        try
        {
            revertPoints = await Task.Run(() => PackageInstaller.ListRevertPoints(instance));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("扫描可回退时间点失败：{0}", ex.Message));
            revertPoints = [];
        }

        var options = new List<ChoiceOption>();
        var detail = new System.Text.StringBuilder();

        if (mapFileOnly)
        {
            detail.Append(Loc.T("地图文件直接从 Maps\\Custom 删除，不需要原版备份。"));
            options.Add(new ChoiceOption(Loc.T("卸载地图文件"), "selective", ButtonTone.Danger));
        }
        else
        {
            if (hasRecord)
            {
                detail.Append(Loc.T("• 选择性卸载：只删除该包装进游戏目录的文件，被它覆盖掉的原版文件从原版备份还原。\n"));

                if (hasOriginalBackup)
                    options.Add(new ChoiceOption(Loc.T("选择性卸载"), "selective", ButtonTone.Solid));
                else
                    detail.Append(Loc.F("  注意：当前实例（{0}）还没有原版备份，无法还原被覆盖的原版文件，只能选全量恢复。\n", kindName));

                detail.Append(Loc.T("• 按文件删除：从安装记录里逐个勾选，只删勾中的文件，其余保留在游戏目录，被覆盖的原版同样从原版备份还原。\n"));
                options.Add(new ChoiceOption(Loc.T("按文件删除…"), "files"));
            }
            else
            {
                detail.Append(Loc.T("包目录里没有找到该包的精确安装记录，无法选择性卸载。\n"));
            }

            detail.Append(Loc.T("• 全量恢复原版：清空当前实例的游戏目录，再用原版备份整体覆盖，") +
                          Loc.T("实例上安装的所有包都会被移除（破坏性操作）。\n"));

            if (PathGuard.IsInside(instance.EffectiveGameDir, instance.InstallRecordsDirectory))
                detail.Append(Loc.T("  ⚠️ 该实例的安装记录就位于游戏目录内，全量恢复后会被清除。\n"));

            if (hasOriginalBackup)
                options.Add(new ChoiceOption(Loc.T("全量恢复原版"), "full", ButtonTone.Danger));
            else
                detail.Append(Loc.F("  但当前没有「{0}」的原版备份（{1}），请先在「实例管理」→「原版备份」页配置原版备份。", kindName, originalBackupPath));
        }

        // 时间点回退与具体包无关，只要游戏目录里还留着 .bak- 备份就提供
        if (revertPoints.Count > 0)
        {
            detail.Append(Loc.T("• 回到某个时间点：把历次安装覆盖文件时留下的 .bak-<时间戳> 备份覆盖回原位置，") +
                          Loc.F("当前有 {0} 个时间点可选。\n", revertPoints.Count));
            options.Add(new ChoiceOption(Loc.T("回到某个时间点…"), "revert"));
        }

        options.Add(new ChoiceOption(Loc.T("取消"), "cancel"));

        var choice = ChoiceWindow.Ask(owner, Loc.T("卸载包"),
            Loc.F("卸载「{0}」（{1}包）", name, PackageTypes.Of(type).DisplayName), detail.ToString(), options.ToArray());

        if (choice is null || choice == "cancel") return;

        if (choice == "files")
        {
            await UninstallFilesAsync(owner, instance, type, name);
            return;
        }

        if (choice == "revert")
        {
            await RevertToPointAsync(owner, instance, revertPoints);
            return;
        }

        if (choice == "full" && !hasOriginalBackup)
        {
            Notify(Loc.F("未找到「{0}」原版备份，无法全量恢复：\n{1}\n\n", kindName, originalBackupPath) +
                   Loc.T("请先在「实例管理」→「原版备份」页配置原版备份。"), Loc.T("卸载包"), MessageBoxImage.Warning);
            return;
        }

        var progress = ProgressWindow.Open(owner, Loc.T("卸载包"),
            choice == "full" ? Loc.T("正在从原版备份恢复…") : Loc.F("正在卸载「{0}」…", name));

        var success = false;
        var message = string.Empty;

        try
        {
            if (choice == "full")
            {
                // 全量恢复：Core 的 Restore 会先把现有内容搬进隔离区，失败可整体回滚
                var backupPath = originalBackupPath;
                var gameDir = instance.EffectiveGameDir;

                var outcome = await Task.Run(() =>
                    BackupService.Restore(backupPath, gameDir, progress.Sample, progress.Token,
                        instance.Kind, instance.EffectiveExecutable));

                success = outcome.Success;
                message = outcome.Message;

                if (outcome.Success)
                {
                    // 游戏目录已回到原版状态，已安装列表与安装记录不再成立
                    instance.ClearInstalled();
                    InstanceStore.Save(instance);
                    InstallRecordStore.DeleteAll(instance);
                    PackageLayerService.Reset(instance);

                    message += Loc.F("\n\n已清空实例「{0}」的已安装记录。", instance.Name);
                }
            }
            else
            {
                var outcome = await Task.Run(() => PackageInstaller.Uninstall(
                    instance, type, name, allowFullRestore: false, progress.Sample, progress.Token));

                success = outcome.Success;
                message = outcome.Message;
            }
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("卸载包失败：{0}", name), ex);
            ShowNotice(Loc.F("卸载失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();

        ShowNotice(message, !success);
        Notify(message, choice == "full" ? Loc.T("全量恢复") : Loc.T("卸载"),
            success ? MessageBoxImage.Information : MessageBoxImage.Warning);

        await RefreshAsync();
    }

    /// <summary>
    /// 「按文件删除」：先让用户从安装记录里勾选文件，确认后交给 Core 逐个删除，
    /// 未勾选的部分留在游戏目录、记录也跟着缩减。
    /// </summary>
    private async Task UninstallFilesAsync(Window? owner, GameInstance instance, PackageType type, string name)
    {
        // 记录名有「去扩展名」与「原名」两种候选，和 HasInstallRecord 一样逐个试；
        // 用实际命中的那个交给 Core —— Core 内部同样按候选名去找记录。
        InstallRecord? record = null;
        var recordName = name;

        foreach (var candidate in InstallRecordStore.CandidateNames(name))
        {
            record = InstallRecordStore.Load(instance, type, candidate);

            if (record is not null)
            {
                recordName = candidate;
                break;
            }
        }

        if (record is not { Files.Count: > 0 })
        {
            ShowNotice(Loc.T("这个包没有精确安装记录，无法按文件删除。"), true);
            return;
        }

        var root = PathGuard.NormalizeRoot(instance.EffectiveGameDir);

        // 记录里的文件可能已被手动删掉，勾选列表里标注一下，用户心里有数
        var items = record.Files.Select(file =>
        {
            var exists = PathGuard.TryResolve(root, file, out var full) && File.Exists(full);
            return new PickItem(file, exists ? file : file + Loc.T("（已不存在）"));
        }).ToList();

        var picked = PickWindow.Pick(owner, Loc.T("按文件删除"),
            Loc.F("从「{0}」的安装记录里勾选要删除的文件（共 {1} 个）：", name, items.Count), items, PickMode.Multi);

        if (picked is null || picked.Count == 0) return;

        // 删文件是破坏性操作，选完必须再确认一次
        var answer = ChoiceWindow.Ask(owner, Loc.T("确认删除文件"),
            Loc.F("将从游戏目录删除这 {0} 个文件。", picked.Count),
            Loc.T("被覆盖的原版文件会从原版备份还原；未勾选的文件保留。这是破坏性操作，删除后无法撤销。"),
            new ChoiceOption(Loc.T("删除"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (answer != "delete") return;

        var progress = ProgressWindow.Open(owner, Loc.T("按文件删除"), Loc.F("正在删除「{0}」的 {1} 个文件…", name, picked.Count));

        var success = false;
        var message = string.Empty;

        try
        {
            var files = picked.ToList();
            var selectedName = recordName;

            var outcome = await Task.Run(() => PackageInstaller.UninstallFiles(
                instance, type, selectedName, files, progress.Sample, progress.Token));

            success = outcome.Success;
            message = outcome.Message;
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("按文件卸载失败：{0}", name), ex);
            ShowNotice(Loc.F("按文件删除失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();

        ShowNotice(message, !success);
        Notify(message, Loc.T("按文件删除"), success ? MessageBoxImage.Information : MessageBoxImage.Warning);

        await RefreshAsync();
    }

    /// <summary>
    /// 「回到某个时间点」：单选一个 .bak- 时间点，二次确认后用备份覆盖回原位。
    /// </summary>
    private async Task RevertToPointAsync(Window? owner, GameInstance instance,
        IReadOnlyList<PackageInstaller.RevertPoint> points)
    {
        var items = points
            .Select(point => new PickItem(point.Stamp, point.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                Loc.F("{0} 个文件 · {1}", point.FileCount, BackupService.FormatSize(point.SizeBytes))))
            .ToList();

        var picked = PickWindow.Pick(owner, Loc.T("回到某个时间点"),
            Loc.T("选择一个要回退到的备份时间点：来自历次安装覆盖文件时留下的 .bak-<时间戳> 备份。"),
            items, PickMode.Single);

        if (picked is null || picked.Count == 0) return;

        var stamp = picked[0];
        var point = points.FirstOrDefault(item => string.Equals(item.Stamp, stamp, StringComparison.OrdinalIgnoreCase));

        if (point is null) return;

        // 回退会用备份盖掉当前文件，同样属于破坏性操作，必须再明确确认一次
        var answer = ChoiceWindow.Ask(owner, Loc.T("确认回退"),
            Loc.F("回到 {0:yyyy-MM-dd HH:mm:ss} 这个时间点？", point.Time),
            Loc.F("会用该时间点的 {0} 个 .bak 备份覆盖当前文件，当前内容会被替换；备份文件本身会保留。\n", point.FileCount) +
            Loc.T("如果这个时间点对应某个包的安装，该包会被视为已撤销：新建的文件会删除，并从「已安装」列表移除。"),
            new ChoiceOption(Loc.T("回退"), "revert", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (answer != "revert") return;

        var progress = ProgressWindow.Open(owner, Loc.T("回到时间点"),
            Loc.F("正在回退到 {0:yyyy-MM-dd HH:mm:ss}…", point.Time));

        var success = false;
        var message = string.Empty;

        try
        {
            var outcome = await Task.Run(() => PackageInstaller.RevertToPoint(
                instance, stamp, progress.Sample, progress.Token));

            success = outcome.Success;
            message = outcome.Message;
        }
        catch (Exception ex)
        {
            progress.Finish();
            Log.Error(Loc.F("按时间点回退失败：{0}", stamp), ex);
            ShowNotice(Loc.F("回退失败：{0}", ex.Message), true);
            return;
        }

        progress.Finish();

        ShowNotice(message, !success);
        Notify(message, Loc.T("回到时间点"), success ? MessageBoxImage.Information : MessageBoxImage.Warning);

        await RefreshAsync();
    }

    /// <summary>
    /// 「清理备份」：列出游戏目录里的所有 <c>.bak-</c> 时间点，
    /// 支持手动多选删除，或一键只保留最近 N 个。
    /// </summary>
    private async void OnCleanBackupsClick(object sender, RoutedEventArgs e)
    {
        var instance = InstanceManager.Current;
        if (instance is null)
        {
            ShowNotice(Loc.T("请先在「游戏实例」页创建并选择一个实例。"), true);
            return;
        }

        IReadOnlyList<PackageInstaller.RevertPoint> points;
        try
        {
            points = await Task.Run(() => PackageInstaller.ListRevertPoints(instance));
        }
        catch (Exception ex)
        {
            Log.Error(Loc.T("扫描备份时间点失败"), ex);
            ShowNotice(Loc.F("扫描备份失败：{0}", ex.Message), true);
            return;
        }

        if (points.Count == 0)
        {
            Notify(Loc.T("当前实例的游戏目录里没有可清理的 .bak- 备份。"), Loc.T("清理备份"), MessageBoxImage.Information);
            return;
        }

        var owner = Window.GetWindow(this);
        var total = points.Sum(point => point.SizeBytes);

        var choice = ChoiceWindow.Ask(owner, Loc.T("清理备份"),
            Loc.F("当前有 {0} 个时间点，共 {1}。", points.Count, BackupService.FormatSize(total)),
            Loc.T("删除后这些时间点将无法再回退；游戏文件本身不受影响。"),
            new ChoiceOption(Loc.T("手动选择…"), "pick"),
            new ChoiceOption(Loc.T("只保留最近几个…"), "keep"),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (choice is null || choice == "cancel") return;

        List<PackageInstaller.RevertPoint> doomed;

        if (choice == "pick")
        {
            var items = points
                .Select(point => new PickItem(point.Stamp, point.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                    Loc.F("{0} 个文件 · {1}", point.FileCount, BackupService.FormatSize(point.SizeBytes))))
                .ToList();

            var picked = PickWindow.Pick(owner, Loc.T("清理备份"),
                Loc.T("勾选要删除的时间点（更早的时间点通常可以放心删掉）："), items, PickMode.Multi);

            if (picked is null || picked.Count == 0) return;

            var wanted = new HashSet<string>(picked, StringComparer.OrdinalIgnoreCase);
            doomed = points.Where(point => wanted.Contains(point.Stamp)).ToList();
        }
        else
        {
            var input = TextInputWindow.Ask(owner, Loc.T("只保留最近几个"),
                Loc.T("输入要保留的时间点数量，更早的备份会被删除。"), "5",
                Loc.T("例如 5 表示只保留最近 5 个时间点"),
                value => int.TryParse(value.Trim(), out var number) && number >= 0
                    ? null
                    : Loc.T("请输入 0 或正整数"));

            if (input is null) return;
            if (!int.TryParse(input.Trim(), out var keep) || keep < 0) return;

            // points 已按时间倒序，跳过前 keep 个就是更早的
            doomed = points.Skip(keep).ToList();
        }

        if (doomed.Count == 0)
        {
            Notify(Loc.T("没有需要删除的时间点。"), Loc.T("清理备份"), MessageBoxImage.Information);
            return;
        }

        var freed = doomed.Sum(point => point.SizeBytes);

        var confirm = ChoiceWindow.Ask(owner, Loc.T("确认删除备份"),
            Loc.F("将删除 {0} 个时间点、共 {1}。", doomed.Count, BackupService.FormatSize(freed)),
            Loc.T("这是破坏性操作：删除后无法再回退到这些时间点，也无法撤销。"),
            new ChoiceOption(Loc.T("删除"), "delete", ButtonTone.Danger),
            new ChoiceOption(Loc.T("取消"), "cancel"));

        if (confirm != "delete") return;

        var stamps = doomed.Select(point => point.Stamp).ToList();
        var (deleted, failed) = await Task.Run(() => PackageInstaller.DeleteRevertPoints(instance, stamps));

        var message = failed == 0
            ? Loc.F("已清理 {0} 个时间点，删除 {1} 个备份文件。", doomed.Count, deleted)
            : Loc.F("已删除 {0} 个备份文件，{1} 个删除失败（可能正被占用）。", deleted, failed);

        ShowNotice(message, failed > 0);
        Notify(message, Loc.T("清理备份"), failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    /// <summary>是否查得到可用于卸载的精确安装记录（记录里必须真有文件清单）。</summary>
    private static bool HasInstallRecord(GameInstance instance, PackageType type, string packageName)
    {
        foreach (var candidate in InstallRecordStore.CandidateNames(packageName))
        {
            if (InstallRecordStore.Load(instance, type, candidate) is { Files.Count: > 0 }) return true;
        }

        return false;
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
