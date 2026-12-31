using System.Windows;
using HMOL.App.Controls;
using HMOL.App.Windows;
using HMOL.Core.Instances;
using HMOL.Core.Localization;

namespace HMOL.App.Pages;

/// <summary>
/// 实例管理页：把原版备份、实例、包、存档、备份与清理功能收进一个带子侧栏的页面。
/// 本身只是宿主，真正的界面由六个子页提供；子侧栏的选中态由 <see cref="MainWindow"/> 负责。
/// </summary>
public partial class PageInstanceManager : LauncherPage
{
    private readonly LauncherPage[] _views;
    private int _category;

    public PageInstanceManager()
    {
        InitializeComponent();

        var instances = new PageInstances();
        instances.SetEmbeddedHeader(Loc.T("实例列表"), Loc.T("选择当前实例，启动、编辑、复制、导入或导出实例"));

        _views =
        [
            new PageOriginalBackups(),
            instances,
            new PagePackages(),
            new PageInstanceSaves(),
            new PageInstanceBackups(),
            new PageInstanceTools()
        ];

        foreach (var view in _views)
        {
            view.Visibility = Visibility.Collapsed;
            ViewHost.Children.Add(view);
        }
    }

    /// <summary>子页数量：原版备份 / 实例列表 / 包管理 / 存档管理 / 备份管理 / 工具与清理。</summary>
    public override int SubViewCount => _views.Length;

    /// <summary>自检走窗口那条路，让侧栏与子页一起切换。</summary>
    public override void SelectSubView(int index)
        => (Window.GetWindow(this) as MainWindow)?.SelectInstanceManagerCategory(index);

    /// <summary>本页自己管入场动画（交给当前子页播）。</summary>
    public override bool HandlesEnterAnimation => true;

    /// <summary>切入本页前由窗口调用：只切子页显隐，不动画（入场动画由 <see cref="OnEnter"/> 的子页负责）。</summary>
    internal void PrepareCategory(int index)
    {
        index = Math.Clamp(index, 0, _views.Length - 1);

        for (var i = 0; i < _views.Length; i++)
            _views[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;

        _category = index;
    }

    /// <summary>供实例卡片跳转：切到「工具与清理」子页并立刻体检指定实例。</summary>
    internal void ShowHealthFor(GameInstance instance)
    {
        SwitchCategory(5);
        (_views[5] as PageInstanceTools)?.RunHealthFor(instance);
    }

    /// <summary>在本页内切换子页：旧子页收掉动画，新子页播放进入动画。</summary>
    internal void SwitchCategory(int index)
    {
        index = Math.Clamp(index, 0, _views.Length - 1);
        if (index == _category && _views[index].Visibility == Visibility.Visible) return;

        var visible = IsVisible;
        if (visible) _views[_category].OnLeave();
        _views[_category].Visibility = Visibility.Collapsed;

        _category = index;
        _views[index].Visibility = Visibility.Visible;

        if (visible) _views[index].OnEnter();
    }

    public override void OnEnter()
    {
        _views[_category].Visibility = Visibility.Visible;
        _views[_category].OnEnter();
    }

    public override void OnLeave() => _views[_category].OnLeave();

    public override void OnDestroyed()
    {
        foreach (var view in _views)
        {
            view.OnLeave();
            view.OnDestroyed();
        }
    }
}
