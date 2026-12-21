using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using HMOL.App.Theme;
using HMOL.Core.App;
using HMOL.Core.Festivals;

namespace HMOL.App.Views;

/// <summary>
/// 节日装饰层：根据当天日期自动绘制对应的节日氛围（雪花、灯笼、花瓣、星月、红星、彩带、叶片、细雨）。
///
/// <para>
/// 放在主窗口背景层之上、所有内容之下，只负责飘落 / 闪烁的轻量矢量粒子，不拦截鼠标，也不改主题色。
/// 粒子位置全部由「启动时间 + 归一化坐标」实时算出，不做逐帧状态更新，窗口缩放也不用重建。
/// 窗口最小化、隐藏或游戏运行时由主窗口调用 <see cref="SetPaused"/> 暂停，不白烧 CPU。
/// </para>
/// </summary>
public sealed class FestivalOverlay : FrameworkElement
{
    /// <summary>帧间隔（秒），约 25 fps；飘落类装饰不需要更高帧率。</summary>
    private const double FrameSeconds = 0.04;

    private readonly DispatcherTimer _frameTimer = new() { Interval = TimeSpan.FromSeconds(FrameSeconds) };

    /// <summary>跨过零点后要换节日：每 10 分钟重新按日期判定一次即可，没必要每秒算。</summary>
    private readonly DispatcherTimer _dateTimer = new() { Interval = TimeSpan.FromMinutes(10) };

    private readonly Random _random = new();
    private readonly List<Particle> _particles = [];

    private FestivalDefinition? _definition;
    private FestivalDecoration _decoration;
    private double _elapsed;
    private bool _paused;
    private bool _loaded;
    private bool _dark = true;

    private Brush? _moonBrush;
    private Brush? _moonGlowBrush;

    private static readonly Geometry StarGeometry = BuildStar();

    private static readonly Geometry CrescentGeometry = BuildCrescent();

    public FestivalOverlay()
    {
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;

        _frameTimer.Tick += (_, _) => OnFrameTick();
        _dateTimer.Tick += (_, _) => Refresh();

        Loaded += (_, _) =>
        {
            _loaded = true;
            ThemeService.ThemeChanged += OnThemeChanged;
            Refresh();
            _dateTimer.Start();
        };

        Unloaded += (_, _) =>
        {
            _loaded = false;
            ThemeService.ThemeChanged -= OnThemeChanged;
            _dateTimer.Stop();
            _frameTimer.Stop();
        };
    }

    /// <summary>主窗口最小化 / 收起到托盘 / 游戏运行时暂停绘制，恢复后再继续。</summary>
    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;

        _paused = paused;
        SyncFrameTimer();
    }

    private void OnThemeChanged() => Refresh();

    /// <summary>
    /// 按当前日期、节日特效开关与明暗模式刷新：同一天同一节日且明暗没变时什么都不做。
    /// 设置页切换开关后由主窗口直接调用，立即生效。
    /// </summary>
    public void Refresh()
    {
        var definition = SettingsStore.Current.FestivalEffectsEnabled
            ? FestivalCalendar.ActiveOn(DateTime.Now)?.Definition
            : null;

        if (definition?.Key == _definition?.Key && ThemeService.IsDark == _dark) return;

        Apply(definition);
    }

    private void Apply(FestivalDefinition? definition)
    {
        _definition = definition;
        _dark = ThemeService.IsDark;
        _particles.Clear();
        _elapsed = 0;
        _moonBrush = null;
        _moonGlowBrush = null;

        if (definition is null)
        {
            Visibility = Visibility.Collapsed;
            _frameTimer.Stop();
            InvalidateVisual();
            return;
        }

        _decoration = definition.Decoration;
        BuildParticles(definition);

        Visibility = Visibility.Visible;
        SyncFrameTimer();
        InvalidateVisual();
    }

    private void SyncFrameTimer()
    {
        var shouldRun = _loaded && !_paused && _definition is not null && IsVisible;

        if (shouldRun)
        {
            if (!_frameTimer.IsEnabled) _frameTimer.Start();
        }
        else
        {
            _frameTimer.Stop();
        }
    }

    private void OnFrameTick()
    {
        if (_paused || _definition is null) return;

        _elapsed += FrameSeconds;
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    // ————— 粒子构建 —————

    private void BuildParticles(FestivalDefinition definition)
    {
        var palette = new List<Color>();

        foreach (var hex in definition.Colors)
        {
            if (ThemeService.TryParseColor(hex, out var parsed))
                palette.Add(Adapt(parsed, _dark));
        }

        if (palette.Count == 0) palette.Add(Colors.White);

        Color At(int index) => palette[((index % palette.Count) + palette.Count) % palette.Count];

        var density = Math.Clamp(definition.Density, 0.2, 2.0);
        int Count(int baseCount) => Math.Max(1, (int)Math.Round(baseCount * density));

        var r = _random;

        switch (definition.Decoration)
        {
            case FestivalDecoration.Snow:
                for (var i = 0; i < Count(32); i++)
                {
                    // 主色占大头，其余颜色零星点缀（例如圣诞的雪花里夹少量红绿）
                    var color = r.NextDouble() < 0.72 ? At(0) : At(1 + r.Next(palette.Count - 1));

                    _particles.Add(new Particle
                    {
                        X = 0.03 + r.NextDouble() * 0.94,
                        Y = r.NextDouble(),
                        Speed = 0.035 + r.NextDouble() * 0.05,
                        Size = 1.8 + r.NextDouble() * 3.2,
                        Sway = 0.008 + r.NextDouble() * 0.022,
                        SwaySpeed = 0.5 + r.NextDouble() * 1.1,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Brush = MakeBrush(color, 0.45 + r.NextDouble() * 0.35)
                    });
                }
                break;

            case FestivalDecoration.Lantern:
                for (var i = 0; i < Count(9); i++)
                {
                    var body = At(0);
                    var accent = At(1);
                    var size = 13 + r.NextDouble() * 14;

                    _particles.Add(new Particle
                    {
                        X = 0.05 + r.NextDouble() * 0.9,
                        Y = r.NextDouble(),
                        Speed = -(0.012 + r.NextDouble() * 0.022),
                        Size = size,
                        Sway = 0.012 + r.NextDouble() * 0.035,
                        SwaySpeed = 0.35 + r.NextDouble() * 0.5,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = 4 + r.NextDouble() * 4,
                        RotationSpeed = 0.6 + r.NextDouble() * 0.6,
                        Brush = MakeBrush(body, 0.68 + r.NextDouble() * 0.16),
                        Brush2 = MakeBrush(accent, 0.9),
                        GlowBrush = MakeBrush(body, 0.12),
                        Pen = MakePen(accent, 0.85, Math.Max(1.2, size * 0.075))
                    });
                }
                break;

            case FestivalDecoration.Petal:
                for (var i = 0; i < Count(18); i++)
                {
                    var color = At(r.Next(palette.Count));

                    _particles.Add(new Particle
                    {
                        X = 0.04 + r.NextDouble() * 0.92,
                        Y = r.NextDouble(),
                        Speed = 0.03 + r.NextDouble() * 0.045,
                        Size = 5 + r.NextDouble() * 6,
                        Sway = 0.015 + r.NextDouble() * 0.035,
                        SwaySpeed = 0.4 + r.NextDouble() * 0.9,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = r.NextDouble() * 360,
                        RotationSpeed = (r.NextDouble() - 0.5) * 120,
                        Brush = MakeBrush(color, 0.55 + r.NextDouble() * 0.25)
                    });
                }
                break;

            case FestivalDecoration.Leaf:
                for (var i = 0; i < Count(14); i++)
                {
                    var color = At(r.Next(palette.Count));

                    _particles.Add(new Particle
                    {
                        X = 0.04 + r.NextDouble() * 0.92,
                        Y = r.NextDouble(),
                        Speed = 0.035 + r.NextDouble() * 0.05,
                        Size = 7 + r.NextDouble() * 7,
                        Sway = 0.015 + r.NextDouble() * 0.035,
                        SwaySpeed = 0.4 + r.NextDouble() * 0.8,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = r.NextDouble() * 360,
                        RotationSpeed = (r.NextDouble() - 0.5) * 90,
                        Brush = MakeBrush(color, 0.55 + r.NextDouble() * 0.25),
                        Pen = MakePen(Mix(color, Colors.Black, 0.35), 0.45, 1)
                    });
                }
                break;

            case FestivalDecoration.Rain:
                for (var i = 0; i < Count(44); i++)
                {
                    var color = At(r.Next(palette.Count));

                    _particles.Add(new Particle
                    {
                        X = r.NextDouble() * 1.08 - 0.04,
                        Y = r.NextDouble(),
                        Speed = 0.55 + r.NextDouble() * 0.55,
                        Size = 12 + r.NextDouble() * 14,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Pen = MakePen(color, 0.22 + r.NextDouble() * 0.26, 1 + r.NextDouble() * 0.5)
                    });
                }
                break;

            case FestivalDecoration.Confetti:
                for (var i = 0; i < Count(26); i++)
                {
                    var color = At(r.Next(palette.Count));

                    _particles.Add(new Particle
                    {
                        X = 0.03 + r.NextDouble() * 0.94,
                        Y = r.NextDouble(),
                        Speed = 0.06 + r.NextDouble() * 0.11,
                        Size = 4 + r.NextDouble() * 4.5,
                        Sway = 0.01 + r.NextDouble() * 0.03,
                        SwaySpeed = 0.5 + r.NextDouble() * 1.0,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = r.NextDouble() * 360,
                        RotationSpeed = (r.NextDouble() < 0.5 ? -1 : 1) * (120 + r.NextDouble() * 260),
                        Shape = i % 3 == 0 ? 1 : 0,
                        Brush = MakeBrush(color, 0.7 + r.NextDouble() * 0.25)
                    });
                }
                break;

            case FestivalDecoration.StarShower:
                for (var i = 0; i < Count(16); i++)
                {
                    var color = At(r.Next(palette.Count));

                    _particles.Add(new Particle
                    {
                        X = 0.04 + r.NextDouble() * 0.92,
                        Y = r.NextDouble(),
                        Speed = 0.035 + r.NextDouble() * 0.05,
                        Size = 5.5 + r.NextDouble() * 7.5,
                        Sway = 0.01 + r.NextDouble() * 0.025,
                        SwaySpeed = 0.4 + r.NextDouble() * 0.7,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = r.NextDouble() * 360,
                        RotationSpeed = (r.NextDouble() - 0.5) * 70,
                        Brush = MakeBrush(color, 0.55 + r.NextDouble() * 0.3)
                    });
                }
                break;

            case FestivalDecoration.StarMoon:
                var moonColor = At(0);
                _moonBrush = MakeBrush(moonColor, 0.82);
                _moonGlowBrush = MakeBrush(moonColor, 0.1);

                for (var i = 0; i < Count(26); i++)
                {
                    var color = At(r.Next(palette.Count));

                    _particles.Add(new Particle
                    {
                        X = 0.04 + r.NextDouble() * 0.92,
                        Y = 0.06 + r.NextDouble() * 0.8,
                        Size = 1.2 + r.NextDouble() * 2.4,
                        Phase = r.NextDouble() * Math.PI * 2,
                        TwinkleSpeed = 0.7 + r.NextDouble() * 2.0,
                        Brush = MakeBrush(color, 1)
                    });
                }
                break;
        }
    }

    // ————— 绘制 —————

    protected override void OnRender(DrawingContext dc)
    {
        if (_definition is null || _particles.Count == 0) return;

        var w = ActualWidth;
        var h = ActualHeight;

        if (w <= 1 || h <= 1) return;

        var t = _elapsed;

        switch (_decoration)
        {
            case FestivalDecoration.Snow:
                DrawSnow(dc, t, w, h);
                break;

            case FestivalDecoration.Lantern:
                DrawLanterns(dc, t, w, h);
                break;

            case FestivalDecoration.Petal:
                DrawEllipses(dc, t, w, h, 0.34, 0.56, withVein: false);
                break;

            case FestivalDecoration.Leaf:
                DrawEllipses(dc, t, w, h, 0.3, 0.55, withVein: true);
                break;

            case FestivalDecoration.Rain:
                DrawRain(dc, t, w, h);
                break;

            case FestivalDecoration.Confetti:
                DrawConfetti(dc, t, w, h);
                break;

            case FestivalDecoration.StarShower:
                DrawStarShower(dc, t, w, h);
                break;

            case FestivalDecoration.StarMoon:
                DrawStarMoon(dc, t, w, h);
                break;
        }
    }

    private void DrawSnow(DrawingContext dc, double t, double w, double h)
    {
        foreach (var p in _particles)
        {
            var x = SwayX(p, t, w);
            var y = FallY(p, t, h, 30);
            dc.DrawEllipse(p.Brush, null, new Point(x, y), p.Size, p.Size);
        }
    }

    private void DrawEllipses(DrawingContext dc, double t, double w, double h, double radiusX, double radiusY, bool withVein)
    {
        foreach (var p in _particles)
        {
            var x = SwayX(p, t, w);
            var y = FallY(p, t, h, 30);
            var angle = p.Rotation + t * p.RotationSpeed;

            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle));

            dc.DrawEllipse(p.Brush, null, new Point(0, 0), p.Size * radiusX, p.Size * radiusY);

            if (withVein && p.Pen is not null)
                dc.DrawLine(p.Pen, new Point(0, -p.Size * radiusY * 0.82), new Point(0, p.Size * radiusY * 0.82));

            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawLanterns(DrawingContext dc, double t, double w, double h)
    {
        foreach (var p in _particles)
        {
            var x = SwayX(p, t, w);
            var y = FallY(p, t, h, 60);
            var angle = Math.Sin(t * p.RotationSpeed + p.Phase) * p.Rotation;

            var bodyWidth = p.Size * 0.82;
            var bodyHeight = p.Size;
            var capWidth = bodyWidth * 0.5;
            var capHeight = bodyHeight * 0.14;

            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle));

            if (p.GlowBrush is not null)
                dc.DrawEllipse(p.GlowBrush, null, new Point(0, 0), bodyWidth * 0.98, bodyHeight * 0.98);

            dc.DrawRoundedRectangle(p.Brush, null,
                new Rect(-bodyWidth / 2, -bodyHeight / 2, bodyWidth, bodyHeight),
                bodyWidth * 0.42, bodyWidth * 0.42);

            dc.DrawRectangle(p.Brush2, null, new Rect(-capWidth / 2, -bodyHeight / 2 - capHeight * 0.6, capWidth, capHeight));
            dc.DrawRectangle(p.Brush2, null, new Rect(-capWidth / 2, bodyHeight / 2 - capHeight * 0.4, capWidth, capHeight));

            if (p.Pen is not null)
            {
                dc.DrawLine(p.Pen, new Point(0, bodyHeight / 2 + capHeight * 0.6),
                    new Point(0, bodyHeight / 2 + bodyHeight * 0.55));
            }

            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawRain(DrawingContext dc, double t, double w, double h)
    {
        foreach (var p in _particles)
        {
            var y = Wrap01(p.Y + t * p.Speed) * (h + 40) - 20;
            var x = p.X * w;
            var length = p.Size;

            if (p.Pen is not null)
                dc.DrawLine(p.Pen, new Point(x, y), new Point(x - length * 0.22, y + length));
        }
    }

    private void DrawConfetti(DrawingContext dc, double t, double w, double h)
    {
        foreach (var p in _particles)
        {
            var x = SwayX(p, t, w);
            var y = FallY(p, t, h, 30);
            var angle = p.Rotation + t * p.RotationSpeed;
            var flutter = 0.35 + 0.65 * Math.Abs(Math.Sin(t * 2.2 + p.Phase));

            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle));

            if (p.Shape == 0)
            {
                var width = p.Size;
                var height = Math.Max(1.4, p.Size * 0.42 * flutter);
                dc.DrawRoundedRectangle(p.Brush, null, new Rect(-width / 2, -height / 2, width, height), 1, 1);
            }
            else
            {
                var width = p.Size * 1.35;
                var height = Math.Max(1.2, p.Size * 0.22);
                dc.DrawRoundedRectangle(p.Brush, null, new Rect(-width / 2, -height / 2, width, height), 1, 1);
            }

            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawStarShower(DrawingContext dc, double t, double w, double h)
    {
        foreach (var p in _particles)
        {
            var x = SwayX(p, t, w);
            var y = FallY(p, t, h, 30);
            var angle = p.Rotation + t * p.RotationSpeed;

            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle));
            dc.PushTransform(new ScaleTransform(p.Size, p.Size));
            dc.DrawGeometry(p.Brush, null, StarGeometry);
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawStarMoon(DrawingContext dc, double t, double w, double h)
    {
        if (_moonBrush is not null)
        {
            var radius = Math.Min(w, h) * 0.052;
            var mx = w * 0.845;
            var my = h * 0.24;

            if (_moonGlowBrush is not null)
                dc.DrawEllipse(_moonGlowBrush, null, new Point(mx, my), radius * 1.62, radius * 1.62);

            dc.PushTransform(new TranslateTransform(mx, my));
            dc.PushTransform(new RotateTransform(-25));
            dc.PushTransform(new ScaleTransform(radius, radius));
            dc.DrawGeometry(_moonBrush, null, CrescentGeometry);
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        foreach (var p in _particles)
        {
            var x = p.X * w;
            var y = p.Y * h;
            var alpha = 0.22 + 0.62 * (0.5 + 0.5 * Math.Sin(t * p.TwinkleSpeed + p.Phase));

            dc.PushOpacity(alpha);
            dc.DrawEllipse(p.Brush, null, new Point(x, y), p.Size, p.Size);
            dc.Pop();
        }
    }

    // ————— 运动与工具 —————

    private static double SwayX(Particle p, double t, double w)
        => (p.X + Math.Sin(t * p.SwaySpeed + p.Phase) * p.Sway) * w;

    private static double FallY(Particle p, double t, double h, double margin)
        => Wrap01(p.Y + t * p.Speed) * (h + margin * 2) - margin;

    /// <summary>把数值卷回 [0,1)，负数也能正确处理（灯笼往上飘时 Speed 为负）。</summary>
    private static double Wrap01(double value) => value - Math.Floor(value);

    private static Color Adapt(Color color, bool dark)
        => dark
            ? Mix(color, Colors.White, 0.08)
            : Mix(color, Color.FromRgb(0x2B, 0x32, 0x42), 0.28);

    private static Color Mix(Color a, Color b, double amount)
        => Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * amount),
            (byte)Math.Round(a.G + (b.G - a.G) * amount),
            (byte)Math.Round(a.B + (b.B - a.B) * amount));

    private static Brush MakeBrush(Color color, double alpha)
    {
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    private static Pen MakePen(Color color, double alpha, double thickness)
    {
        var pen = new Pen(MakeBrush(color, alpha), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        return pen;
    }

    private static Geometry BuildStar()
    {
        var geometry = new StreamGeometry();

        using (var ctx = geometry.Open())
        {
            const int points = 5;
            const double outer = 1.0;
            const double inner = 0.42;

            for (var i = 0; i < points * 2; i++)
            {
                var radius = i % 2 == 0 ? outer : inner;
                var angle = -Math.PI / 2 + i * Math.PI / points;
                var point = new Point(Math.Cos(angle) * radius, Math.Sin(angle) * radius);

                if (i == 0) ctx.BeginFigure(point, isFilled: true, isClosed: true);
                else ctx.LineTo(point, isStroked: true, isSmoothJoin: false);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    private static Geometry BuildCrescent()
    {
        var outer = new EllipseGeometry(new Point(0, 0), 1, 1);
        var inner = new EllipseGeometry(new Point(0.38, -0.18), 0.88, 0.88);

        var combined = Geometry.Combine(outer, inner, GeometryCombineMode.Exclude, null);
        combined.Freeze();
        return combined;
    }

    private sealed class Particle
    {
        public double X;
        public double Y;
        public double Speed;
        public double Size;
        public double Phase;
        public double Sway;
        public double SwaySpeed;
        public double Rotation;
        public double RotationSpeed;
        public double TwinkleSpeed;
        public int Shape;

        public Brush? Brush;
        public Brush? Brush2;
        public Brush? GlowBrush;
        public Pen? Pen;
    }
}
