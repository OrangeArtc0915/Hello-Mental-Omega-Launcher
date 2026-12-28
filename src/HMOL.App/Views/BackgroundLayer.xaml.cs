using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HMOL.App.Animation;
using HMOL.Core.App;
using HMOL.Core.Appearance;
using HMOL.Core.Logging;
using HMOL.Core.Localization;

namespace HMOL.App.Views;

/// <summary>
/// 铺满整个窗口的个性化背景层（含标题栏与侧栏）：支持静态图、动图（GIF 逐帧）、视频（静音循环）。
/// 放在窗口内容栅格的第一个子元素位置，所以它在所有界面之下；没设背景时整层透明，露出主题渐变。
/// 参考 Tool\src\StardewLauncher.App\Views\BackgroundLayer。
///
/// 自己解码 GIF 而不是引第三方库：WPF 自带的 GifBitmapDecoder 已经能拿到每一帧和帧延时，
/// 配一个 DispatcherTimer 就是播放器，不值得为一个背景功能加依赖。
///
/// 与旧版的对应关系：图片 / GIF / 视频的判定与模糊见 HMOL_qt.py 第 6538-6710 行（_draw_image_bg），
/// 视频的循环与暗化见第 6712-6741 行（_draw_video_bg）。
/// </summary>
public partial class BackgroundLayer : UserControl
{
    /// <summary>模糊半径上限，与 BackgroundSettings.BlurRadius 的取值范围一致。</summary>
    private const int MaxBlurRadius = 30;

    private readonly DispatcherTimer _gifTimer = new();

    /// <summary>轮播定时器：按设置的间隔换下一张。</summary>
    private readonly DispatcherTimer _rotateTimer = new();

    private readonly Random _random = new();

    /// <summary>图片的模糊效果。在代码里挂而不是写进 XAML：效果对象不适合用 x:Name 取。</summary>
    private readonly BlurEffect _blur = new() { Radius = 0, RenderingBias = RenderingBias.Performance };

    /// <summary>
    /// GIF 的原始帧。GIF 里除首帧外的帧通常只存「本帧新画的那块矩形」+ 相对画布的偏移，
    /// 而 WPF 的 <see cref="GifBitmapDecoder"/> **不会**帮你合成：把每帧直接当整图交给 Image，
    /// 每帧会被各自拉伸铺满窗口，动起来就是「局部放大 + 乱跳」。
    /// 所以这里保留原始像素，播放时按偏移叠到画布上再显示。
    /// </summary>
    private sealed record GifFrame(byte[] Pixels, int Stride, Int32Rect Rect, byte Disposal, TimeSpan Delay);

    private List<GifFrame> _gifFrames = [];
    private int _gifIndex;

    /// <summary>合成画布（BGRA、画布尺寸）；disposal=3 要还原的那一份；画布对应的位图。</summary>
    private byte[]? _gifCanvas;
    private byte[]? _gifSnapshot;
    private WriteableBitmap? _gifBitmap;
    private int _gifWidth;
    private int _gifHeight;

    /// <summary>画布上当前显示的是第几帧（−1 表示画布是空的）。</summary>
    private int _gifShown = -1;

    /// <summary>动图 / 视频这类异步素材的淡入时长：等第一帧真出来了再淡入，否则先闪一下空背景。</summary>
    private int _pendingFadeMs;

    private int _loadVersion;
    private bool _paused;
    private bool _videoOpened;
    private string? _appliedPath;

    /// <summary>当前是否走平铺渲染（Rectangle + ImageBrush），以及上次应用的填充方式。</summary>
    private bool _tiling;
    private BackgroundFill _appliedFill = BackgroundFill.Cover;

    /// <summary>当前轮播队列与位置；队列内容由设置里的清单派生。</summary>
    private List<string> _rotationQueue = [];
    private int _rotationIndex;
    private string _rotationKey = string.Empty;

    /// <summary>当前页的独立背景（null 表示跟随全局）。</summary>
    private string? _pageOverride;

    public BackgroundLayer()
    {
        InitializeComponent();

        ImgBackground.Effect = _blur;
        _gifTimer.Tick += OnGifTick;
        _rotateTimer.Tick += OnRotateTick;
    }

    /// <summary>
    /// 按设置铺背景：先按轮播编排算出「这一张」，再走单张应用。
    /// <paramref name="overrideFile"/> 不为空时用它顶替当前背景（每页独立背景用）。
    /// 主窗口在应用外观 / 主题变化 / 页面切换时调用。
    /// </summary>
    public void ApplyFromSettings(string? overrideFile = null)
    {
        var background = SettingsStore.Current.Background;
        var performance = SettingsStore.Current.PerformanceMode;

        _pageOverride = overrideFile;

        ArrangeRotation(background);

        if (!background.Parallax || performance)
        {
            TfParallax.X = 0;
            TfParallax.Y = 0;
        }

        var fileName = overrideFile ?? (_rotationQueue.Count > 0
            ? _rotationQueue[Math.Clamp(_rotationIndex, 0, _rotationQueue.Count - 1)]
            : background.FileName);

        // 性能模式关闭模糊这类重特效，只保留暗化
        Apply(fileName, performance ? 0 : background.BlurRadius, background.DimPercent, background.FadeMs);
    }

    /// <summary>鼠标视差：nx / ny 是 −1..1 的归一化位置。关闭视差或性能模式时把位移归零。</summary>
    public void SetParallax(double nx, double ny)
    {
        if (!SettingsStore.Current.Background.Parallax || SettingsStore.Current.PerformanceMode)
        {
            TfParallax.X = 0;
            TfParallax.Y = 0;
            return;
        }

        const double maxShift = 14;
        TfParallax.X = -Math.Clamp(nx, -1, 1) * maxShift;
        TfParallax.Y = -Math.Clamp(ny, -1, 1) * maxShift;
    }

    /// <summary>
    /// 按设置铺背景。<paramref name="fileName"/> 是素材目录下的文件名；为空、文件不存在或类型不认识时
    /// 本层保持透明，露出主题渐变。
    /// </summary>
    public void Apply(string? fileName, int blurRadius, int dimPercent, int fadeMs)
    {
        var path = BackgroundService.ResolveExistingFile(fileName);
        var fill = SettingsStore.Current.Background.Fill;

        // 只动了模糊 / 暗化 / 填充方式，素材本身没换：别重头解码大图，更别让视频重头播
        if (path is not null && string.Equals(path, _appliedPath, StringComparison.OrdinalIgnoreCase))
        {
            ApplyLook(path, blurRadius, dimPercent);
            if (fill != _appliedFill) ApplyFill(path, fill);
            return;
        }

        Reset();

        if (path is null)
        {
            Log.Info(Loc.T("背景：未设置素材或素材已丢失，使用主题渐变"));
            return;
        }

        var kind = BackgroundService.DetectKind(path);
        if (kind == BackgroundKind.None)
        {
            Log.Warn(Loc.F("背景：无法识别的素材类型，使用主题渐变（{0}）", Path.GetFileName(path)));
            return;
        }

        var blur = ApplyLook(path, blurRadius, dimPercent);

        // 先归零：新画面出现之前不能让上一张背景闪一帧，淡入会把它推回 1
        PanRoot.Opacity = 0;
        _pendingFadeMs = fadeMs;
        var asyncImage = false;

        try
        {
            switch (kind)
            {
                case BackgroundKind.Video:
                    ApplyFill(path, fill);
                    StartVideo(path);
                    break;

                case BackgroundKind.Gif:
                    ApplyFill(path, fill);
                    LoadGif(path);
                    break;

                default:
                    ApplyFill(path, fill);

                    if (_tiling)
                    {
                        ShowTiled(path);
                        Log.Info(Loc.F("背景：图片平铺 {0}（{1}）", Path.GetFileName(path), FillText(fill)));
                    }
                    else
                    {
                        // 大图解码放到后台线程，切页/启动时不阻塞界面线程；完成后按版本号防串图
                        var version = _loadVersion;
                        Log.Info(Loc.F("背景：图片 {0}（模糊 {1}，暗化 {2}%，{3}）", Path.GetFileName(path), blur, dimPercent, FillText(fill)));
                        _ = LoadImageAsync(path, version);
                        asyncImage = true;
                    }
                    break;
            }

            _appliedPath = path;
            _appliedFill = fill;
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("背景加载失败，回退主题渐变：{0}", ex.Message));
            Reset();
            return;
        }

        // 动图 / 视频 / 异步图片要等首帧出来再淡入，否则会先闪一下空背景再蹦出画面
        if (kind is BackgroundKind.Gif or BackgroundKind.Video) return;
        if (asyncImage) return;

        FadeIn(fadeMs);
    }

    private static string FillText(BackgroundFill fill) => fill switch
    {
        BackgroundFill.Fit => Loc.T("适应"),
        BackgroundFill.Fill => Loc.T("拉伸"),
        BackgroundFill.Tile => Loc.T("平铺"),
        _ => Loc.T("铺满")
    };

    /// <summary>
    /// 按填充方式配置静态图 / 视频的显示。平铺只对静态图片有意义，动图与视频退回铺满。
    /// </summary>
    private void ApplyFill(string path, BackgroundFill fill)
    {
        _tiling = fill == BackgroundFill.Tile && BackgroundService.DetectKind(path) == BackgroundKind.Image;

        if (_tiling) return;

        var stretch = fill switch
        {
            BackgroundFill.Fit => Stretch.Uniform,
            BackgroundFill.Fill => Stretch.Fill,
            _ => Stretch.UniformToFill
        };

        ImgBackground.Stretch = stretch;
        VidBackground.Stretch = stretch;
    }

    /// <summary>静态图片平铺：用带 TileMode 的 ImageBrush 铺在 Rectangle 上。</summary>
    private void ShowTiled(string path)
    {
        var image = LoadFrozen(path);

        // 平铺单元按原图比例缩到不超过 480 DIP，免得一张 4K 图平铺出来跟单张没区别
        var longest = Math.Max(image.PixelWidth, image.PixelHeight);
        var scale = longest > 0 ? Math.Min(1.0, 480.0 / longest) : 1.0;

        var brush = new ImageBrush(image)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, Math.Max(1, image.PixelWidth * scale), Math.Max(1, image.PixelHeight * scale)),
            Stretch = Stretch.Fill,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top
        };
        brush.Freeze();

        RecBackground.Fill = brush;
        RecBackground.Visibility = Visibility.Visible;
    }

    // ————— 轮播 —————

    /// <summary>按设置重建轮播队列；清单没变时不打断当前进度。</summary>
    private void ArrangeRotation(BackgroundSettings background)
    {
        var playlist = background.RotateEnabled
            ? background.Playlist.Where(name => BackgroundService.ResolveExistingFile(name) is not null).ToList()
            : [];

        var key = string.Join("|", playlist);

        if (!string.Equals(key, _rotationKey, StringComparison.Ordinal))
        {
            _rotationKey = key;
            _rotationQueue = playlist;

            // 当前背景就在清单里时从它开始，免得一进来就跳走
            var current = background.FileName;
            var found = current is null
                ? -1
                : _rotationQueue.FindIndex(name => string.Equals(name, current, StringComparison.OrdinalIgnoreCase));

            _rotationIndex = found >= 0 ? found : 0;
        }

        RestartRotateTimer(background);
    }

    private void RestartRotateTimer(BackgroundSettings background)
    {
        _rotateTimer.Stop();

        if (_paused || !background.RotateEnabled || _rotationQueue.Count <= 1) return;

        _rotateTimer.Interval = TimeSpan.FromSeconds(background.RotateSeconds);
        _rotateTimer.Start();
    }

    private void OnRotateTick(object? sender, EventArgs e)
    {
        _rotateTimer.Stop();

        if (_paused || _rotationQueue.Count == 0) return;

        var background = SettingsStore.Current.Background;

        _rotationIndex = background.RotateShuffle
            ? NextShuffledIndex()
            : (_rotationIndex + 1) % _rotationQueue.Count;

        // 走 ApplyFromSettings 而不是直接 Apply：当前页有独立背景时它继续生效
        ApplyFromSettings(_pageOverride);
    }

    /// <summary>随机挑一张不等于当前的，避免连续两次同一张。</summary>
    private int NextShuffledIndex()
    {
        if (_rotationQueue.Count <= 1) return 0;

        int next;
        do { next = _random.Next(_rotationQueue.Count); } while (next == _rotationIndex);

        return next;
    }

    /// <summary>应用模糊与暗化。返回实际生效的模糊半径。</summary>
    private int ApplyLook(string path, int blurRadius, int dimPercent)
    {
        var kind = BackgroundService.DetectKind(path);

        // 压暗层的颜色取主题的窗口底色（深色主题近黑、浅色主题近白），跟着主题自动变，
        // 免得把颜色写死在代码里
        OverlayDim.SetResourceReference(Border.BackgroundProperty, "Surface.Window");
        OverlayDim.Opacity = Math.Clamp(dimPercent, 0, 80) / 100d;

        // 视频不叠模糊：MediaElement 的画面不走常规渲染链，BlurEffect 要么不生效、
        // 要么逼它整帧软件合成；旧版对视频同样只做暗化（HMOL_qt.py 第 6712 行 _draw_video_bg）
        var blur = kind == BackgroundKind.Video ? 0 : Math.Clamp(blurRadius, 0, MaxBlurRadius);

        if (kind == BackgroundKind.Video && blurRadius > 0)
            Log.Info(Loc.T("背景：视频不支持模糊，已只应用暗化（与旧版行为一致）"));

        _blur.Radius = blur;

        // 模糊会把图片边缘糊成半透明，把承载容器按半径向外撑开，多出来的部分由外层裁掉
        var bleed = blur > 0 ? Math.Min(48, (int)Math.Ceiling(blur * 1.5) + 4) : 0;
        PanMedia.Margin = bleed == 0 ? new Thickness(0) : new Thickness(-bleed);

        return blur;
    }

    /// <summary>窗口最小化时停掉动图与视频，别白烧 CPU。</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;

        if (VidBackground.Visibility == Visibility.Visible)
        {
            try
            {
                if (paused) VidBackground.Pause();
                else if (_videoOpened) VidBackground.Play();
            }
            catch (Exception ex)
            {
                Log.Warn(Loc.F("背景视频{0}失败：{1}", (paused ? Loc.T("暂停") : Loc.T("恢复")), ex.Message));
            }
        }

        if (paused) _gifTimer.Stop();
        else ScheduleNextGifFrame();

        // 最小化时停掉轮播，恢复时按设置重新排期
        if (paused) _rotateTimer.Stop();
        else RestartRotateTimer(SettingsStore.Current.Background);
    }

    // ————— 动图 —————

    /// <summary>解码放后台线程：几十帧的图在主线程解会卡一下。合成放到显示时做，内存才不会被帧数放大。</summary>
    private async void LoadGif(string file)
    {
        var version = ++_loadVersion;

        try
        {
            var (frames, width, height) = await Task.Run(() => DecodeGif(file));

            // 期间用户可能又换了背景，丢弃过期结果
            if (version != _loadVersion) return;

            if (frames.Count == 0 || width <= 0 || height <= 0)
            {
                Log.Warn(Loc.T("动图背景里没有可播放的帧，回退主题渐变"));
                Reset();
                return;
            }

            _gifFrames = frames;
            _gifIndex = 0;
            _gifWidth = width;
            _gifHeight = height;

            _gifCanvas = new byte[width * height * 4];
            _gifSnapshot = null;
            _gifShown = -1;
            _gifBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);

            ImgBackground.Source = _gifBitmap;
            ImgBackground.Visibility = Visibility.Visible;

            ShowGifFrame(0);

            ScheduleNextGifFrame();
            FadeIn(_pendingFadeMs);

            Log.Info(Loc.F("背景：动图 {0}（{1} 帧，画布 {2}×{3}）", Path.GetFileName(file), frames.Count, width, height));
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("动图背景加载失败：{0}", ex.Message));

            if (version == _loadVersion) Reset();
        }
    }

    /// <summary>
    /// 解码并把每帧的原始像素取出来（BGRA）。画布尺寸取所有帧矩形的并集——
    /// 首帧不一定是整张画布，按并集算才不会把最后一帧的右下角切掉。
    /// </summary>
    private static (List<GifFrame> Frames, int Width, int Height) DecodeGif(string file)
    {
        var decoder = new GifBitmapDecoder(
            new Uri(Path.GetFullPath(file)),
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);

        var frames = new List<GifFrame>(decoder.Frames.Count);
        var width = 0;
        var height = 0;

        foreach (var frame in decoder.Frames)
        {
            var rect = ReadFrameRect(frame);
            var pixels = CopyPixels(frame, out var stride);

            frames.Add(new GifFrame(pixels, stride, rect, ReadDisposal(frame), ReadFrameDelay(frame)));

            width = Math.Max(width, rect.X + rect.Width);
            height = Math.Max(height, rect.Y + rect.Height);
        }

        return (frames, width, height);
    }

    /// <summary>取帧的 BGRA 像素（GIF 可能解成索引色 / Pbgra32，统一下再叠）。</summary>
    private static byte[] CopyPixels(BitmapFrame frame, out int stride)
    {
        BitmapSource source = frame;

        if (source.Format != PixelFormats.Bgra32)
            source = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);

        stride = source.PixelWidth * 4;

        var pixels = new byte[stride * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);

        return pixels;
    }

    /// <summary>帧在画布里的位置与大小；元数据读不到就按「整帧铺在左上角」处理。</summary>
    private static Int32Rect ReadFrameRect(BitmapFrame frame)
    {
        try
        {
            // ContainsQuery 在 BitmapMetadata 上，frame.Metadata 的静态类型是 ImageMetadata，得先转
            if (frame.Metadata is BitmapMetadata metadata &&
                metadata.ContainsQuery("/imgdesc/Left") && metadata.ContainsQuery("/imgdesc/Top") &&
                metadata.ContainsQuery("/imgdesc/Width") && metadata.ContainsQuery("/imgdesc/Height"))
            {
                return new Int32Rect(
                    Convert.ToInt32(metadata.GetQuery("/imgdesc/Left")),
                    Convert.ToInt32(metadata.GetQuery("/imgdesc/Top")),
                    Convert.ToInt32(metadata.GetQuery("/imgdesc/Width")),
                    Convert.ToInt32(metadata.GetQuery("/imgdesc/Height")));
            }
        }
        catch
        {
            // 读不到就按整帧处理，不为此报错
        }

        return new Int32Rect(0, 0, frame.PixelWidth, frame.PixelHeight);
    }

    /// <summary>帧的处置方式：0 / 1 保留、2 清回背景色、3 还原到画这帧之前。</summary>
    private static byte ReadDisposal(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata && metadata.ContainsQuery("/grctlext/Disposal"))
                return Convert.ToByte(metadata.GetQuery("/grctlext/Disposal"));
        }
        catch
        {
            // 同上：读不到就按「保留」处理
        }

        return 0;
    }

    private static TimeSpan ReadFrameDelay(BitmapFrame frame)
    {
        // GIF 的帧延时存在 Graphic Control Extension 里，单位是 1/100 秒
        const int fallback = 100;

        try
        {
            if (frame.Metadata is BitmapMetadata metadata && metadata.ContainsQuery("/grctlext/Delay"))
            {
                var raw = metadata.GetQuery("/grctlext/Delay");

                // 0 与 1（<20ms）在绝大多数浏览器里都被当成「太快了」，按 100ms 处理
                if (raw is ushort hundredths && hundredths >= 2)
                    return TimeSpan.FromMilliseconds(hundredths * 10);
            }
        }
        catch
        {
            // 元数据读不到就用默认值，不值得为此报错
        }

        return TimeSpan.FromMilliseconds(fallback);
    }

    /// <summary>
    /// 把第 <paramref name="index"/> 帧叠到画布上并显示。
    /// 先按上一帧的处置方式整理画布（清掉 / 还原），再按偏移把这一帧的像素贴上去。
    /// 合成只针对当前这一帧做，所以内存不会被帧数放大（大动图也不会把内存吃穿）。
    /// </summary>
    private void ShowGifFrame(int index)
    {
        if (_gifCanvas is null || _gifBitmap is null) return;
        if (index < 0 || index >= _gifFrames.Count) return;

        // 不是「接着上一帧往下走」（首帧、循环回到开头、跳帧）就把画布清零重来
        if (index != _gifShown + 1 || _gifShown < 0)
        {
            Array.Clear(_gifCanvas);
            _gifShown = -1;
            _gifSnapshot = null;
        }
        else if (_gifShown >= 0)
        {
            ApplyDisposal(_gifFrames[_gifShown]);
        }

        var frame = _gifFrames[index];

        // disposal=3 要求「下一帧」画之前还原到本帧之前的样子，先把此刻的画布存一份
        _gifSnapshot = frame.Disposal == 3 ? (byte[])_gifCanvas.Clone() : null;

        BlitGifFrame(frame);

        _gifShown = index;
    }

    /// <summary>按上一帧的处置方式整理画布。</summary>
    private void ApplyDisposal(GifFrame previous)
    {
        if (previous.Disposal == 2)
        {
            ClearGifRect(previous.Rect);
            return;
        }

        if (previous.Disposal != 3 || _gifSnapshot is null || _gifCanvas is null) return;

        // 只有这一帧画过的那块变过，还原它就等于还原整个画布
        var stride = _gifWidth * 4;
        var bytes = previous.Rect.Width * 4;

        for (var y = 0; y < previous.Rect.Height; y++)
        {
            var offset = (previous.Rect.Y + y) * stride + previous.Rect.X * 4;
            Buffer.BlockCopy(_gifSnapshot, offset, _gifCanvas, offset, bytes);
        }

        FlushGifRect(previous.Rect);
    }

    /// <summary>把一帧按偏移贴到画布上：帧里透明的地方保留画布原样（GIF 的增量帧正是靠这个）。</summary>
    private void BlitGifFrame(GifFrame frame)
    {
        if (_gifCanvas is null) return;

        var canvasStride = _gifWidth * 4;
        var rect = frame.Rect;

        for (var y = 0; y < rect.Height; y++)
        {
            var source = y * frame.Stride;
            var target = (rect.Y + y) * canvasStride + rect.X * 4;

            for (var x = 0; x < rect.Width; x++, source += 4, target += 4)
            {
                if (frame.Pixels[source + 3] == 0) continue;

                _gifCanvas[target] = frame.Pixels[source];
                _gifCanvas[target + 1] = frame.Pixels[source + 1];
                _gifCanvas[target + 2] = frame.Pixels[source + 2];
                _gifCanvas[target + 3] = frame.Pixels[source + 3];
            }
        }

        FlushGifRect(rect);
    }

    /// <summary>
    /// 把画布上一块区域推给位图（只上传这一块，不用整张画布重传）。
    /// 注意：WritePixels 自己会 Lock / Unlock 并标记脏区，之后<b>不能</b>再调 AddDirtyRect
    /// （会抛「Cannot call this method while the image is unlocked」）。
    /// </summary>
    private void FlushGifRect(Int32Rect rect)
    {
        if (_gifCanvas is null || _gifBitmap is null) return;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        _gifBitmap.WritePixels(rect, _gifCanvas, _gifWidth * 4, rect.X, rect.Y);
    }

    /// <summary>把画布上一块区域清成透明（disposal=2）。</summary>
    private void ClearGifRect(Int32Rect rect)
    {
        if (_gifCanvas is null) return;
        if (rect.Width <= 0 || rect.Height <= 0) return;

        var stride = _gifWidth * 4;
        var bytes = rect.Width * 4;
        var zero = new byte[bytes];

        for (var y = 0; y < rect.Height; y++)
            Buffer.BlockCopy(zero, 0, _gifCanvas, (rect.Y + y) * stride + rect.X * 4, bytes);

        FlushGifRect(rect);
    }

    private void ScheduleNextGifFrame()
    {
        if (_paused || _gifFrames.Count <= 1) return;

        _gifTimer.Interval = _gifFrames[_gifIndex].Delay;
        _gifTimer.Start();
    }

    private void OnGifTick(object? sender, EventArgs e)
    {
        _gifTimer.Stop();

        if (_paused || _gifFrames.Count == 0) return;

        _gifIndex = (_gifIndex + 1) % _gifFrames.Count;
        ShowGifFrame(_gifIndex);

        ScheduleNextGifFrame();
    }

    // ————— 视频 —————

    /// <summary>
    /// 起播。这里刻意<b>不</b>调 Play：LoadedBehavior 是 Manual，媒体还没 Open 时调 Play 会被丢掉，
    /// 画面就一直黑着。真正的播放放到 MediaOpened 里做。
    /// </summary>
    private void StartVideo(string file)
    {
        _videoOpened = false;

        VidBackground.Visibility = Visibility.Visible;
        VidBackground.Source = new Uri(file);

        Log.Info(Loc.F("背景：视频 {0}，等待解码…", Path.GetFileName(file)));
    }

    private void OnVideoOpened(object sender, RoutedEventArgs e)
    {
        if (VidBackground.Visibility != Visibility.Visible) return;

        _videoOpened = true;

        Log.Info(Loc.F("背景视频已解码：{0}×{1}，", VidBackground.NaturalVideoWidth, VidBackground.NaturalVideoHeight) +
                 Loc.F("时长 {0:0.0} 秒", VidBackground.NaturalDuration.TimeSpan.TotalSeconds));

        try
        {
            VidBackground.Volume = 0;
            VidBackground.Position = TimeSpan.Zero;

            if (!_paused) VidBackground.Play();

            // 画面真出来了才淡入，免得先闪一下空背景
            FadeIn(_pendingFadeMs);
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("背景视频起播失败：{0}", ex.Message));
        }
    }

    /// <summary>解不开就把视频层收掉：宁可露出主题渐变，也不要给用户留一块黑屏。</summary>
    private void OnVideoFailed(object sender, ExceptionRoutedEventArgs e)
    {
        // 换背景时旧媒体也会报失败，那一份已经被收掉了，不用再处理
        if (VidBackground.Visibility != Visibility.Visible) return;

        Log.Warn(Loc.F("背景视频无法解码（{0}），已回退为无背景。", e.ErrorException?.Message ?? Loc.T("未知原因")) +
                 Loc.T("常见原因是系统缺少该视频编码的解码器（HEVC / AV1 / MKV 需另装解码器）"));

        _videoOpened = false;

        try { VidBackground.Stop(); }
        catch { /* 未加载过媒体时 Stop 可能抛异常，忽略 */ }

        VidBackground.Source = null;
        VidBackground.Visibility = Visibility.Collapsed;

        // 视频没了就别再压暗，否则会留下一层灰
        OverlayDim.Opacity = 0;

        // 整层还等着淡入，这里得把它推回可见，否则会一直停在透明
        FadeIn(_pendingFadeMs);
    }

    private void OnVideoEnded(object sender, RoutedEventArgs e)
    {
        if (VidBackground.Visibility != Visibility.Visible || _paused) return;

        // 背景视频要无缝循环，播完回到开头
        try
        {
            VidBackground.Position = TimeSpan.Zero;
            VidBackground.Play();
        }
        catch (Exception ex)
        {
            Log.Warn(Loc.F("背景视频循环播放失败：{0}", ex.Message));
        }
    }

    // ————— 内部 —————

    private async Task LoadImageAsync(string path, int version)
    {
        try
        {
            var image = await Task.Run(() => LoadFrozen(path));

            if (version != _loadVersion || !string.Equals(_appliedPath, path, StringComparison.OrdinalIgnoreCase))
                return;

            ImgBackground.Source = image;
            ImgBackground.Visibility = Visibility.Visible;
            FadeIn(_pendingFadeMs);
        }
        catch (Exception ex)
        {
            if (version != _loadVersion) return;

            Log.Warn(Loc.F("背景加载失败，回退主题渐变：{0}", ex.Message));
            Reset();
        }
    }

    /// <summary>解码成冻结的位图：避免 WPF 一直占着原文件句柄，用户也就删得掉自己的原图。</summary>
    private static BitmapSource LoadFrozen(string file)
    {
        var image = new BitmapImage();

        image.BeginInit();
        image.UriSource = new Uri(file);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        image.EndInit();
        image.Freeze();

        return image;
    }

    /// <summary>切换背景时的淡入：从全透明过渡到不透明。</summary>
    private void FadeIn(int fadeMs)
    {
        // 动画被挂起或时长为 0 时，引擎会直接把终值写进去
        AnimationEngine.Start("backgroundFade", 0, 1, Math.Clamp(fadeMs, 0, 2000), null,
            value => PanRoot.Opacity = value);
    }

    private void Reset()
    {
        _loadVersion++;
        _gifFrames = [];
        _gifIndex = 0;
        _gifCanvas = null;
        _gifSnapshot = null;
        _gifBitmap = null;
        _gifWidth = 0;
        _gifHeight = 0;
        _gifShown = -1;
        _gifTimer.Stop();
        _videoOpened = false;
        _appliedPath = null;

        ImgBackground.Source = null;
        ImgBackground.Visibility = Visibility.Collapsed;

        RecBackground.Fill = null;
        RecBackground.Visibility = Visibility.Collapsed;
        _tiling = false;

        try { VidBackground.Stop(); }
        catch { /* 没加载过媒体时 Stop 可能抛异常，忽略 */ }

        VidBackground.Source = null;
        VidBackground.Visibility = Visibility.Collapsed;

        OverlayDim.Opacity = 0;
        PanRoot.Opacity = 1;
    }
}
