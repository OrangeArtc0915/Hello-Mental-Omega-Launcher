using System.Windows;
using System.Windows.Controls;
using HMOL.App.Services;
using HMOL.Core.App;
using HMOL.Core.Content;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.App.Windows;

/// <summary>
/// 新闻全文窗口：主页只留一条折叠的头条条（省得把默认模式撑得需要滚动），
/// 点开这里看整篇。窗口里可以刷新，刷新后的结果通过 <see cref="Feed"/> 交回主页同步头条。
/// </summary>
public partial class NewsWindow : Window
{
    private bool _running;

    /// <summary>关闭窗口时最新的一份新闻；主页据此更新折叠条上的头条。</summary>
    public NewsFeed Feed { get; private set; }

    public NewsWindow(NewsFeed feed)
    {
        InitializeComponent();

        Feed = feed;
        Render();
    }

    private void Render()
    {
        PanNewsBody.Children.Clear();

        if (!Feed.HasContent)
        {
            var empty = new TextBlock
            {
                Text = Feed.Error is { Length: > 0 } error
                    ? Loc.F("新闻加载失败：{0}", error)
                    : Loc.T("暂时没有新闻。"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };

            empty.SetResourceReference(TextBlock.ForegroundProperty, "Text.Tertiary");
            PanNewsBody.Children.Add(empty);
        }
        else
        {
            MarkdownRenderer.Render(PanNewsBody, MarkdownLite.Parse(Feed.Markdown));
        }

        // 底部一行：更新时间 + 来源提示（走了缓存或失败时说明一下）
        var parts = new List<string>();

        if (Feed.UpdatedAt is { } stamp) parts.Add(Loc.F("更新于 {0:MM-dd HH:mm}", stamp.LocalDateTime));

        if (Feed.Error is { Length: > 0 } reason)
        {
            parts.Add(Feed.HasContent
                ? Loc.F("{0}，当前显示的是缓存内容。", reason)
                : Loc.F("新闻加载失败：{0}", reason));
        }

        LabStatus.Text = string.Join(" · ", parts);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_running) return;

        _running = true;
        BtnRefresh.IsEnabled = false;
        BtnRefresh.Content = Loc.T("刷新中…");

        try
        {
            Feed = await HomeContent.GetNewsAsync(SettingsStore.Current.LauncherUpdateSource, force: true);
            Render();
        }
        catch (Exception ex)
        {
            Log.Info(Loc.F("刷新新闻失败：{0}", ex.Message));
        }
        finally
        {
            _running = false;
            BtnRefresh.IsEnabled = true;
            BtnRefresh.Content = Loc.T("刷新新闻");
        }
    }
}
