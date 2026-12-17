using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HMOL.Core.Content;
using HMOL.Core.IO;
using HMOL.Core.Localization;
using HMOL.Core.Logging;

namespace HMOL.App.Services;

/// <summary>
/// 把 <see cref="MarkdownLite"/> 的解析结果画成 WPF 控件。只覆盖新闻面板真正会用到的几种块，
/// 颜色全部走主题资源，因此明暗模式与强调色切换后会跟着变。
/// </summary>
internal static class MarkdownRenderer
{
    /// <summary>把块列表渲染进指定容器（会先清空容器）。</summary>
    public static void Render(Panel host, IReadOnlyList<MarkdownBlock> blocks)
    {
        host.Children.Clear();

        foreach (var block in blocks)
        {
            var element = Build(block);

            if (element is not null) host.Children.Add(element);
        }
    }

    private static FrameworkElement? Build(MarkdownBlock block)
    {
        switch (block)
        {
            case MarkdownHeading heading:
                return BuildHeading(heading);

            case MarkdownParagraph paragraph:
                return BuildParagraph(paragraph.Inlines);

            case MarkdownListBlock list:
                return BuildList(list);

            case MarkdownQuote quote:
                return BuildQuote(quote.Inlines);

            case MarkdownCodeBlock code:
                return BuildCode(code.Text);

            case MarkdownDivider:
                return new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 4, 0, 10),
                    Background = Resource<Brush>("Border.Default")
                };

            case MarkdownImageBlock image:
                return BuildImage(image);

            default:
                return null;
        }
    }

    private static TextBlock BuildHeading(MarkdownHeading heading)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            FontSize = heading.Level switch
            {
                1 => 17,
                2 => 15,
                3 => 13.5,
                _ => 12.5
            },
            Margin = new Thickness(0, heading.Level == 1 ? 0 : 4, 0, 6)
        };

        text.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        AppendInlines(text, heading.Inlines);

        return text;
    }

    private static TextBlock BuildParagraph(IReadOnlyList<MarkdownInline> inlines)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 21,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Margin = new Thickness(0, 0, 0, 7)
        };

        text.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        AppendInlines(text, inlines);

        return text;
    }

    private static FrameworkElement BuildList(MarkdownListBlock list)
    {
        var host = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };

        for (var index = 0; index < list.Items.Count; index++)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var marker = new TextBlock
            {
                Text = list.Ordered ? $"{index + 1}." : "•",
                FontSize = 12.5,
                LineHeight = 21,
                TextAlignment = TextAlignment.Right,
                Margin = new Thickness(0, 0, 6, 0)
            };

            marker.SetResourceReference(TextBlock.ForegroundProperty, "Text.Tertiary");

            var content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                LineHeight = 21,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight
            };

            content.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
            AppendInlines(content, list.Items[index]);

            Grid.SetColumn(marker, 0);
            Grid.SetColumn(content, 1);

            row.Children.Add(marker);
            row.Children.Add(content);
            host.Children.Add(row);
        }

        return host;
    }

    private static FrameworkElement BuildQuote(IReadOnlyList<MarkdownInline> inlines)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            FontStyle = FontStyles.Italic,
            LineHeight = 20,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };

        text.SetResourceReference(TextBlock.ForegroundProperty, "Text.Tertiary");
        AppendInlines(text, inlines);

        var bar = new Border
        {
            Width = 2,
            Margin = new Thickness(0, 2, 8, 2),
            CornerRadius = new CornerRadius(1)
        };

        bar.SetResourceReference(Border.BackgroundProperty, "Accent.Soft");

        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Grid.SetColumn(bar, 0);
        Grid.SetColumn(text, 1);

        row.Children.Add(bar);
        row.Children.Add(text);

        return row;
    }

    private static FrameworkElement BuildCode(string code)
    {
        var text = new TextBlock
        {
            Text = code,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 11.5,
            LineHeight = 18
        };

        text.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");

        var border = new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8),
            CornerRadius = new CornerRadius(6),
            Child = text
        };

        border.SetResourceReference(Border.BackgroundProperty, "Surface.Sunken");

        return border;
    }

    private static FrameworkElement BuildImage(MarkdownImageBlock block)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxHeight = 220
        };

        _ = LoadImageAsync(image, block.Url);

        var border = new Border
        {
            Child = image,
            Margin = new Thickness(0, 2, 0, 8),
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true
        };

        return border;
    }

    private static async Task LoadImageAsync(Image target, string url)
    {
        try
        {
            var bitmap = await RemoteImageLoader.LoadAsync(url);

            if (bitmap is not null) target.Source = bitmap;
        }
        catch (Exception ex)
        {
            Log.Info(Loc.F("新闻图片加载失败：{0}（{1}）", url, ex.Message));
        }
    }

    /// <summary>把行内片段填进一个 TextBlock：粗体 / 斜体 / 行内代码 / 链接各有对应样式。</summary>
    private static void AppendInlines(TextBlock target, IReadOnlyList<MarkdownInline> inlines)
    {
        foreach (var inline in inlines)
        {
            switch (inline.Kind)
            {
                case MarkdownInlineKind.Bold:
                {
                    var run = new Run(inline.Text) { FontWeight = FontWeights.SemiBold };
                    run.SetResourceReference(TextElement.ForegroundProperty, "Text.Primary");
                    target.Inlines.Add(run);
                    break;
                }

                case MarkdownInlineKind.Italic:
                    target.Inlines.Add(new Run(inline.Text) { FontStyle = FontStyles.Italic });
                    break;

                case MarkdownInlineKind.Code:
                {
                    var run = new Run(inline.Text)
                    {
                        FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                        Background = Resource<Brush>("Surface.Sunken")
                    };

                    target.Inlines.Add(run);
                    break;
                }

                case MarkdownInlineKind.Link:
                {
                    var hyperlink = new Hyperlink(new Run(inline.Text))
                    {
                        Cursor = System.Windows.Input.Cursors.Hand,
                        TextDecorations = null
                    };

                    hyperlink.SetResourceReference(TextElement.ForegroundProperty, "Accent.Base");

                    var url = inline.Url;

                    hyperlink.Click += (_, _) =>
                    {
                        if (string.IsNullOrWhiteSpace(url)) return;

                        try { ShellHelper.OpenUrl(url); }
                        catch (Exception ex) { Log.Info(Loc.F("打开链接失败：{0}（{1}）", url, ex.Message)); }
                    };

                    target.Inlines.Add(hyperlink);
                    break;
                }

                default:
                    target.Inlines.Add(new Run(inline.Text));
                    break;
            }
        }
    }

    private static T? Resource<T>(string key) where T : class
        => Application.Current?.TryFindResource(key) as T;
}

/// <summary>远程图片（新闻插图 / 广告图）的小缓存：同一地址只下一次，解码后冻结以便跨线程复用。</summary>
internal static class RemoteImageLoader
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static readonly Dictionary<string, BitmapImage?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<BitmapImage?> LoadAsync(string url, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        lock (Cache)
        {
            if (Cache.TryGetValue(url, out var cached)) return cached;
        }

        BitmapImage? image = null;

        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);

            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();

            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            image = bitmap;
        }
        catch (Exception ex)
        {
            Log.Info(Loc.F("下载图片失败：{0}（{1}）", url, ex.Message));
        }

        lock (Cache) Cache[url] = image;

        return image;
    }
}
