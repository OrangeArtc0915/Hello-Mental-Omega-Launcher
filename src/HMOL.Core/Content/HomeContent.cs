using System.IO;
using System.Text;
using System.Text.Json;
using HMOL.Core.App;
using HMOL.Core.Localization;
using HMOL.Core.Logging;
using HMOL.Core.Updater;

namespace HMOL.Core.Content;

/// <summary>一条广告。<see cref="ImageUrl"/> 为空时按纯文字横幅显示。</summary>
public sealed record AdItem(string Id, string Title, string Subtitle, string ImageUrl, string LinkUrl);

/// <summary>新闻面板的内容与来源状态。<see cref="Markdown"/> 可能来自网络，也可能来自本地缓存。</summary>
public sealed record NewsFeed(string Markdown, DateTimeOffset? UpdatedAt, bool FromCache, string? Error)
{
    public bool HasContent => !string.IsNullOrWhiteSpace(Markdown);

    public static readonly NewsFeed Empty = new(string.Empty, null, false, null);
}

/// <summary>广告位的内容与来源状态。</summary>
public sealed record AdFeed(IReadOnlyList<AdItem> Items, DateTimeOffset? UpdatedAt, bool FromCache, string? Error)
{
    public bool HasContent => Items.Count > 0;

    public static readonly AdFeed Empty = new([], null, false, null);
}

/// <summary>
/// 主页的远程内容：新闻（<c>news.md</c>）与广告（<c>ads.json</c>）。
///
/// <para>
/// 两个文件都放在仓库 <c>survive</c> 分支根目录，和 <c>download.json</c> 一样走
/// GitHub / Gitee 双线路，改内容不用发新版本。线路顺序沿用设置里的「更新线路」偏好。
/// </para>
///
/// <para>
/// 本地缓存放在 <c>Data\Cache\home\</c>：命中缓存时不发请求；取不到网络时退回缓存并给出原因，
/// 因此断网时新闻 / 广告仍然显示上一次的内容，而不是整块消失。
/// </para>
/// </summary>
public static class HomeContent
{
    /// <summary>内容所在分支。</summary>
    public const string Branch = "survive";

    /// <summary>新闻文件（Markdown）。</summary>
    public const string NewsFile = "news.md";

    /// <summary>广告文件（JSON）。</summary>
    public const string AdsFile = "ads.json";

    /// <summary>缓存有效期：30 分钟内不重复请求。</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    private static string CacheDirectory => Path.Combine(Paths.Cache, "home");

    public static string NewsCachePath => Path.Combine(CacheDirectory, NewsFile);

    public static string AdsCachePath => Path.Combine(CacheDirectory, AdsFile);

    private static string NewsStampPath => NewsCachePath + ".stamp";

    private static string AdsStampPath => AdsCachePath + ".stamp";

    /// <summary>失败冷却：刚失败过的文件在 5 分钟内不再重试，避免每次进主页都白等两轮重试。</summary>
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(5);

    private static DateTimeOffset _newsFailedAt = DateTimeOffset.MinValue;

    private static DateTimeOffset _adsFailedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// 还没配 <c>ads.json</c> 时的占位广告：广告位固定展示，内容没准备好之前先占着一行，
    /// 免得整块消失、布局在「有广告 / 没广告」之间来回跳。没有链接，点了不跳转。
    /// </summary>
    public static AdItem PlaceholderAd => new(
        "placeholder",
        Loc.T("广告位招租"),
        Loc.T("这里将展示公告或推广内容"),
        string.Empty,
        string.Empty);

    // ————— 新闻 —————

    /// <summary>取新闻内容。<paramref name="force"/> 为 true 时忽略缓存有效期，强制联网。</summary>
    public static async Task<NewsFeed> GetNewsAsync(LauncherUpdateSource preferred,
        bool force = false, CancellationToken token = default)
    {
        var (cached, stamp) = ReadCache(NewsCachePath, NewsStampPath);

        if (!force && cached is not null && IsFresh(stamp)) return new NewsFeed(cached, stamp, true, null);

        if (!force && InCooldown(_newsFailedAt)) return new NewsFeed(cached ?? string.Empty, stamp, true, null);

        var (text, error) = await FetchTextAsync(preferred, NewsFile, force, token).ConfigureAwait(false);

        if (text is null) _newsFailedAt = DateTimeOffset.Now;
        else _newsFailedAt = DateTimeOffset.MinValue;

        // 有缓存就先显示缓存：新闻晚一点更新没关系，但别让面板整块消失
        return text is null
            ? new NewsFeed(cached ?? string.Empty, stamp, true, error)
            : new NewsFeed(text, WriteCache(NewsCachePath, NewsStampPath, text), false, null);
    }

    // ————— 广告 —————

    /// <summary>取广告内容。<paramref name="force"/> 为 true 时忽略缓存有效期，强制联网。</summary>
    public static async Task<AdFeed> GetAdsAsync(LauncherUpdateSource preferred,
        bool force = false, CancellationToken token = default)
    {
        var (cached, stamp) = ReadCache(AdsCachePath, AdsStampPath);

        if (!force && cached is not null && IsFresh(stamp))
            return new AdFeed(ParseAds(cached), stamp, true, null);

        if (!force && InCooldown(_adsFailedAt))
            return new AdFeed(ParseAds(cached), stamp, true, null);

        var (text, error) = await FetchTextAsync(preferred, AdsFile, force, token).ConfigureAwait(false);

        _adsFailedAt = text is null ? DateTimeOffset.Now : DateTimeOffset.MinValue;

        return text is null
            ? new AdFeed(ParseAds(cached), stamp, true, error)
            : new AdFeed(ParseAds(text), WriteCache(AdsCachePath, AdsStampPath, text), false, null);
    }

    /// <summary>
    /// 解析广告 JSON。根节点可以是数组，也可以是带 <c>items</c> / <c>ads</c> / <c>list</c> 的对象。
    /// 字段名兼容常见的几种写法（含中文），单项解析失败只跳过该项。
    /// </summary>
    public static IReadOnlyList<AdItem> ParseAds(string? json)
    {
        var result = new List<AdItem>();

        if (string.IsNullOrWhiteSpace(json)) return result;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            var array = root;

            if (root.ValueKind == JsonValueKind.Object)
            {
                array = default;

                foreach (var key in new[] { "items", "ads", "list", "广告" })
                {
                    if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array)
                    {
                        array = value;
                        break;
                    }
                }
            }

            if (array.ValueKind != JsonValueKind.Array) return result;

            var collected = new List<(AdItem Item, int Order, int Position)>();
            var index = 0;

            foreach (var element in array.EnumerateArray())
            {
                index++;

                if (element.ValueKind != JsonValueKind.Object) continue;

                if (ReadBool(element, "enabled", "show", "显示") is false) continue;
                if (ReadBool(element, "hidden", "隐藏") is true) continue;

                var title = ReadString(element, "title", "name", "标题", "名称");
                var link = ReadString(element, "link", "url", "href", "链接", "地址");
                var image = ReadString(element, "image", "img", "imageUrl", "pic", "图片");
                var subtitle = ReadString(element, "subtitle", "desc", "description", "note", "副标题", "说明");

                if (title.Length == 0 && image.Length == 0) continue;

                var id = ReadString(element, "id", "key", "标识");

                if (id.Length == 0) id = $"ad-{index}";

                collected.Add((new AdItem(id, title, subtitle, image, link), ReadOrder(element), index));
            }

            // order / weight 小者在前；没写的排在后面，并保持文件里的顺序
            return collected
                .OrderBy(pair => pair.Order)
                .ThenBy(pair => pair.Position)
                .Select(pair => pair.Item)
                .ToList();
        }
        catch (JsonException ex)
        {
            Log.Warn(Loc.F("广告文件解析失败：{0}", ex.Message));
            return result;
        }
    }

    // ————— 内部：双线路取文本 —————

    private static IEnumerable<(string Name, string Url)> Sources(LauncherUpdateSource preferred, string file)
    {
        var gitee = $"{AppInfo.GiteeUrl}/raw/{Branch}/{file}";
        var github = AppInfo.GitHubUrl
            .Replace("https://github.com/", "https://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase)
            + $"/{Branch}/{file}";

        return preferred == LauncherUpdateSource.Gitee
            ? [("Gitee", gitee), ("GitHub", github)]
            : [("GitHub", github), ("Gitee", gitee)];
    }

    private static async Task<(string? Text, string? Error)> FetchTextAsync(LauncherUpdateSource preferred,
        string file, bool force, CancellationToken token)
    {
        var errors = new List<string>();

        foreach (var (name, url) in Sources(preferred, file))
        {
            token.ThrowIfCancellationRequested();

            try
            {
                // 内存里也有一层 5 分钟缓存；强制刷新时先把它丢掉，否则「刷新」按钮等于没点
                if (force) HttpDownloader.InvalidateCache(url);

                var text = await HttpDownloader
                    .GetStringAsync(url, LauncherUpdater.UserAgent, token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(text))
                {
                    errors.Add(name);
                    continue;
                }

                return (text, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"{name}（{ex.Message}）");
                Log.Warn(Loc.F("获取 {0} 失败：{1}", file, ex.Message));
            }
        }

        return (null, Loc.T("两个线路都获取失败：") + string.Join("；", errors));
    }

    // ————— 内部：缓存 —————

    private static (string? Text, DateTimeOffset? Stamp) ReadCache(string path, string stampPath)
    {
        try
        {
            if (!File.Exists(path)) return (null, null);

            var text = File.ReadAllText(path, Encoding.UTF8);
            DateTimeOffset? stamp = null;

            if (File.Exists(stampPath)
                && DateTimeOffset.TryParse(File.ReadAllText(stampPath).Trim(), out var parsed))
                stamp = parsed;

            return (text, stamp);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("读取主页内容缓存失败：{0}（{1}）", path, ex.Message));
            return (null, null);
        }
    }

    private static bool IsFresh(DateTimeOffset? stamp)
        => stamp is { } value && DateTimeOffset.Now - value < CacheTtl;

    private static bool InCooldown(DateTimeOffset failedAt)
        => failedAt != DateTimeOffset.MinValue && DateTimeOffset.Now - failedAt < FailureCooldown;

    /// <summary>写缓存并返回这次的时间戳。写不进去也不算失败：下次照样能联网取。</summary>
    private static DateTimeOffset WriteCache(string path, string stampPath, string text)
    {
        var now = DateTimeOffset.Now;

        try
        {
            Directory.CreateDirectory(CacheDirectory);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            File.WriteAllText(stampPath, now.ToString("O"), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("写入主页内容缓存失败：{0}（{1}）", path, ex.Message));
        }

        return now;
    }

    // ————— 内部：JSON 取值 —————

    private static int ReadOrder(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return int.MaxValue;

        foreach (var key in new[] { "order", "weight", "sort", "排序", "顺序" })
        {
            if (!TryGet(element, key, out var value)) continue;

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;

            if (value.ValueKind == JsonValueKind.String
                && int.TryParse(value.GetString(), out var parsed)) return parsed;
        }

        return int.MaxValue;
    }

    private static string ReadString(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!TryGet(element, key, out var value)) continue;
            if (value.ValueKind != JsonValueKind.String) continue;

            var text = value.GetString();

            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }

        return string.Empty;
    }

    private static bool? ReadBool(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!TryGet(element, key, out var value)) continue;

            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => value.TryGetInt32(out var number) && number != 0,
                JsonValueKind.String => value.GetString()?.Trim().ToLowerInvariant() is "true" or "1" or "是" or "yes",
                _ => null
            };
        }

        return null;
    }

    private static bool TryGet(JsonElement element, string key, out JsonElement value)
    {
        if (element.TryGetProperty(key, out value)) return true;

        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase)) continue;

            value = property.Value;
            return true;
        }

        return false;
    }
}
