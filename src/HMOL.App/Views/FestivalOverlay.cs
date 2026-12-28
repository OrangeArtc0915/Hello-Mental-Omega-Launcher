using System.Diagnostics;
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
/// 粒子位置全部由「经过时间 + 归一化坐标」实时算出，不做逐帧状态更新，窗口缩放也不用重建。
/// 窗口最小化、隐藏或游戏运行时由主窗口调用 <see cref="SetPaused"/> 暂停，不白烧 CPU。
/// 鼠标位置由主窗口通过 <see cref="SetPointer"/> 传入，产生很轻的视差与风感，仍然不拦截任何输入。
/// </para>
/// </summary>
public sealed class FestivalOverlay : FrameworkElement
{
    /// <summary>帧间隔（毫秒），约 30fps；飘落类装饰不需要更高帧率。</summary>
    private const double FrameIntervalMs = 33;

    /// <summary>单帧最大推进时间，避免窗口卡顿后切回时粒子瞬移。</summary>
    private const double MaxFrameSeconds = 0.1;

    /// <summary>参考窗口尺寸（DIP）：主窗口默认高度约 680，粒子尺寸以它为基准做温和缩放。</summary>
    private const double ReferenceSize = 680;

    /// <summary>节日切换时的交叉淡入淡出时长（秒）。</summary>
    private const double TransitionSeconds = 0.55;

    /// <summary>指针跟随的收敛速度（每秒），越大跟得越紧。</summary>
    private const double PointerFollowRate = 5.5;

    private readonly DispatcherTimer _frameTimer = new(DispatcherPriority.Render)
    {
        Interval = TimeSpan.FromMilliseconds(FrameIntervalMs)
    };

    /// <summary>跨过零点后要换节日：每 10 分钟重新按日期判定一次即可，没必要每秒算。</summary>
    private readonly DispatcherTimer _dateTimer = new() { Interval = TimeSpan.FromMinutes(10) };

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Random _random = new();

    private RenderState? _state;
    private RenderState? _outgoing;
    private double _transition = 1;
    private double _lastTickSeconds = -1;
    private double _time;

    private double _pointerX;
    private double _pointerY;
    private double _targetPointerX;
    private double _targetPointerY;

    private FestivalDefinition? _definition;
    private bool _paused;
    private bool _loaded;
    private bool _dark = true;

    private static readonly Geometry StarGeometry = BuildStar();
    private static readonly Geometry CrescentGeometry = BuildCrescent();
    private static readonly Geometry PetalGeometry = BuildPetal();
    private static readonly Geometry LeafGeometry = BuildLeaf();
    private static readonly Geometry LeafVeinGeometry = BuildLeafVeins();
    private static readonly Brush HighlightBrush = RadialGlow(Colors.White, 0.26);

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

    /// <summary>
    /// 传入鼠标在主窗口里的归一化位置（−1..1），用于很轻的视差与风感。
    /// 装饰层本身不接收鼠标事件，由主窗口统一转发；离开窗口时传 (0, 0) 即可平滑回中。
    /// </summary>
    public void SetPointer(double nx, double ny)
    {
        _targetPointerX = Math.Clamp(nx, -1, 1);
        _targetPointerY = Math.Clamp(ny, -1, 1);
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
        _targetPointerX = 0;
        _targetPointerY = 0;

        // 旧画面先留着做交叉淡出，新画面同时淡入，避免切换节日 / 明暗时生硬跳变
        var previous = _state;
        _outgoing = previous;
        _transition = previous is null ? 1 : 0;
        _state = definition is null ? null : CreateState(definition);

        if (_state is null && _outgoing is null)
        {
            Visibility = Visibility.Collapsed;
            _frameTimer.Stop();
            InvalidateVisual();
            return;
        }

        Visibility = Visibility.Visible;
        _lastTickSeconds = -1;
        SyncFrameTimer();
        InvalidateVisual();
    }

    private void SyncFrameTimer()
    {
        var shouldRun = _loaded && !_paused && (_state is not null || _outgoing is not null)
                        && Visibility == Visibility.Visible;

        if (shouldRun)
        {
            if (_frameTimer.IsEnabled) return;

            _lastTickSeconds = -1;
            _frameTimer.Start();
        }
        else
        {
            _frameTimer.Stop();
        }
    }

    private void OnFrameTick()
    {
        if (_paused) return;

        var now = _clock.Elapsed.TotalSeconds;
        var dt = _lastTickSeconds < 0
            ? FrameIntervalMs / 1000d
            : Math.Clamp(now - _lastTickSeconds, 0.001, MaxFrameSeconds);
        _lastTickSeconds = now;

        _time += dt;

        // 指针平滑跟随，避免鼠标一动装饰就同步抖动
        var follow = 1 - Math.Exp(-dt * PointerFollowRate);
        _pointerX += (_targetPointerX - _pointerX) * follow;
        _pointerY += (_targetPointerY - _pointerY) * follow;

        if (_outgoing is not null)
        {
            _transition = Math.Min(1, _transition + dt / TransitionSeconds);
            if (_transition >= 1) _outgoing = null;
        }

        InvalidateVisual();

        if (_state is null && _outgoing is null)
        {
            Visibility = Visibility.Collapsed;
            SyncFrameTimer();
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    // ————— 粒子构建 —————

    private RenderState CreateState(FestivalDefinition definition)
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
        var state = new RenderState { Definition = definition, Decoration = definition.Decoration };

        switch (definition.Decoration)
        {
            case FestivalDecoration.Snow:
                for (var i = 0; i < Count(32); i++)
                {
                    // 主色占大头，其余颜色零星点缀（例如圣诞的雪花里夹少量红绿）
                    var accent = palette.Count > 1 && r.NextDouble() > 0.78;
                    var color = accent ? At(1 + r.Next(palette.Count - 1)) : At(0);
                    var size = 1.45 + r.NextDouble() * 2.75;
                    var alpha = 0.45 + r.NextDouble() * 0.32;
                    var crystal = size > 2.2 && r.NextDouble() < 0.5;
                    var swaySpeed = 0.35 + r.NextDouble() * 0.75;

                    state.Particles.Add(new Particle
                    {
                        X = 0.02 + r.NextDouble() * 0.96,
                        Y = r.NextDouble(),
                        Speed = 0.032 + r.NextDouble() * 0.048,
                        Size = size,
                        Sway = 0.010 + r.NextDouble() * 0.022,
                        SwaySpeed = swaySpeed,
                        Sway2 = 0.003 + r.NextDouble() * 0.006,
                        Sway2Speed = swaySpeed * 1.8 + 0.4,
                        DriftSpeed = 0.55 + r.NextDouble() * 0.8,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = crystal ? r.NextDouble() * 360 : 0,
                        RotationSpeed = crystal ? (r.NextDouble() - 0.5) * 16 : 0,
                        EdgeFade = 44 + r.NextDouble() * 26,
                        Depth = 0.45 + r.NextDouble() * 0.85,
                        Shape = crystal ? 1 : 0,
                        Brush = RadialCore(color, alpha),
                        GlowBrush = RadialGlow(color, alpha * 0.26),
                        CrystalPen = crystal
                            ? MakePen(color, Math.Min(0.78, alpha + 0.16), Math.Max(0.8, size * 0.17))
                            : null
                    });
                }
                break;

            case FestivalDecoration.Lantern:
                for (var i = 0; i < Count(9); i++)
                {
                    var body = At(0);
                    var accent = At(1);
                    var size = 18 + r.NextDouble() * 14;
                    var darkBody = Mix(body, Colors.Black, 0.42);

                    state.Particles.Add(new Particle
                    {
                        X = 0.05 + r.NextDouble() * 0.90,
                        Y = r.NextDouble(),
                        Speed = -(0.010 + r.NextDouble() * 0.017),
                        Size = size,
                        Sway = 0.010 + r.NextDouble() * 0.030,
                        SwaySpeed = 0.30 + r.NextDouble() * 0.42,
                        Sway2 = 0.004 + r.NextDouble() * 0.008,
                        Sway2Speed = 0.75 + r.NextDouble() * 0.55,
                        DriftSpeed = 0.45 + r.NextDouble() * 0.5,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = 3.5 + r.NextDouble() * 3.5,
                        RotationSpeed = 0.55 + r.NextDouble() * 0.45,
                        EdgeFade = 64 + size,
                        Depth = 0.8 + r.NextDouble() * 0.55,
                        Brush = LinearSheen(body, 0.68 + r.NextDouble() * 0.14, 0.44, 0.34),
                        Brush2 = LinearSheen(accent, 0.86 + r.NextDouble() * 0.08, 0.35, 0.25),
                        GlowBrush = RadialGlow(Mix(body, accent, 0.30), 0.15 + r.NextDouble() * 0.04),
                        ShadowBrush = RadialGlow(Colors.Black, 0.16),
                        HighlightBrush = HighlightBrush,
                        Pen = MakePen(accent, 0.64, Math.Max(0.9, size * 0.045)),
                        Pen2 = MakePen(darkBody, 0.32, Math.Max(0.8, size * 0.04))
                    });
                }
                break;

            case FestivalDecoration.Petal:
                for (var i = 0; i < Count(20); i++)
                {
                    var color = At(r.Next(palette.Count));

                    state.Particles.Add(new Particle
                    {
                        X = 0.03 + r.NextDouble() * 0.94,
                        Y = r.NextDouble(),
                        Speed = 0.028 + r.NextDouble() * 0.043,
                        Size = 3.6 + r.NextDouble() * 3.8,
                        Sway = 0.014 + r.NextDouble() * 0.034,
                        SwaySpeed = 0.38 + r.NextDouble() * 0.75,
                        Sway2 = 0.005 + r.NextDouble() * 0.009,
                        Sway2Speed = 0.9 + r.NextDouble() * 0.9,
                        DriftSpeed = 0.5 + r.NextDouble() * 0.8,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = r.NextDouble() * 360,
                        RotationSpeed = (r.NextDouble() - 0.5) * 85,
                        Swing = 8 + r.NextDouble() * 14,
                        SwingSpeed = 0.5 + r.NextDouble() * 0.8,
                        TumbleSpeed = 0.7 + r.NextDouble() * 1.2,
                        EdgeFade = 40 + r.NextDouble() * 24,
                        Depth = 0.55 + r.NextDouble() * 0.75,
                        Brush = LinearSheen(color, 0.52 + r.NextDouble() * 0.24, 0.50, 0.16),
                        Pen = MakePen(Mix(color, Colors.White, 0.4), 0.42, 0.045)
                    });
                }
                break;

            case FestivalDecoration.Leaf:
                for (var i = 0; i < Count(16); i++)
                {
                    var color = At(r.Next(palette.Count));

                    state.Particles.Add(new Particle
                    {
                        X = 0.04 + r.NextDouble() * 0.92,
                        Y = r.NextDouble(),
                        Speed = 0.032 + r.NextDouble() * 0.048,
                        Size = 5.0 + r.NextDouble() * 5.0,
                        Sway = 0.014 + r.NextDouble() * 0.032,
                        SwaySpeed = 0.36 + r.NextDouble() * 0.7,
                        Sway2 = 0.005 + r.NextDouble() * 0.008,
                        Sway2Speed = 0.85 + r.NextDouble() * 0.8,
                        DriftSpeed = 0.45 + r.NextDouble() * 0.75,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = r.NextDouble() * 360,
                        RotationSpeed = (r.NextDouble() - 0.5) * 70,
                        Swing = 7 + r.NextDouble() * 12,
                        SwingSpeed = 0.45 + r.NextDouble() * 0.65,
                        TumbleSpeed = 0.5 + r.NextDouble() * 0.9,
                        EdgeFade = 42 + r.NextDouble() * 24,
                        Depth = 0.5 + r.NextDouble() * 0.8,
                        Brush = LinearSheen(color, 0.58 + r.NextDouble() * 0.22, 0.28, 0.40),
                        Pen = MakePen(Mix(color, Colors.Black, 0.4), 0.45, 0.045)
                    });
                }
                break;

            case FestivalDecoration.Rain:
                for (var i = 0; i < Count(46); i++)
                {
                    var color = At(r.Next(palette.Count));
                    var alpha = 0.22 + r.NextDouble() * 0.26;

                    state.Particles.Add(new Particle
                    {
                        X = r.NextDouble() * 1.08 - 0.04,
                        Y = r.NextDouble(),
                        Speed = 0.52 + r.NextDouble() * 0.52,
                        Size = 12 + r.NextDouble() * 15,
                        Phase = r.NextDouble() * Math.PI * 2,
                        DriftSpeed = 0.8 + r.NextDouble() * 0.8,
                        EdgeFade = 24 + r.NextDouble() * 14,
                        Depth = 0.4 + r.NextDouble() * 0.8,
                        Pen = MakePen(color, alpha * 0.45, 0.9 + r.NextDouble() * 0.35),
                        Pen2 = MakePen(Mix(color, Colors.White, 0.18), alpha, 1.05 + r.NextDouble() * 0.45)
                    });
                }
                break;

            case FestivalDecoration.Confetti:
                for (var i = 0; i < Count(30); i++)
                {
                    var color = At(r.Next(palette.Count));

                    state.Particles.Add(new Particle
                    {
                        X = 0.03 + r.NextDouble() * 0.94,
                        Y = r.NextDouble(),
                        Speed = 0.055 + r.NextDouble() * 0.10,
                        Size = 4.0 + r.NextDouble() * 4.6,
                        Sway = 0.010 + r.NextDouble() * 0.028,
                        SwaySpeed = 0.45 + r.NextDouble() * 1.0,
                        Sway2 = 0.004 + r.NextDouble() * 0.007,
                        Sway2Speed = 1.1 + r.NextDouble() * 0.8,
                        DriftSpeed = 0.6 + r.NextDouble() * 1.0,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = r.NextDouble() * 360,
                        RotationSpeed = (r.NextDouble() < 0.5 ? -1 : 1) * (90 + r.NextDouble() * 210),
                        Swing = 6 + r.NextDouble() * 12,
                        SwingSpeed = 0.8 + r.NextDouble() * 1.1,
                        TumbleSpeed = 1.4 + r.NextDouble() * 2.0,
                        EdgeFade = 34 + r.NextDouble() * 20,
                        Depth = 0.5 + r.NextDouble() * 0.85,
                        Shape = i % 5 == 0 ? 1 : (i % 5 == 2 ? 2 : 0),
                        Brush = LinearSheen(color, 0.68 + r.NextDouble() * 0.22, 0.42, 0.20)
                    });
                }
                break;

            case FestivalDecoration.StarShower:
                for (var i = 0; i < Count(18); i++)
                {
                    var color = At(r.Next(palette.Count));
                    var swaySpeed = 0.36 + r.NextDouble() * 0.62;

                    state.Particles.Add(new Particle
                    {
                        X = 0.04 + r.NextDouble() * 0.92,
                        Y = r.NextDouble(),
                        Speed = 0.032 + r.NextDouble() * 0.05,
                        Size = 4.2 + r.NextDouble() * 5.8,
                        Sway = 0.010 + r.NextDouble() * 0.024,
                        SwaySpeed = swaySpeed,
                        Sway2 = 0.004 + r.NextDouble() * 0.007,
                        Sway2Speed = swaySpeed * 1.7 + 0.3,
                        DriftSpeed = 0.5 + r.NextDouble() * 0.8,
                        Phase = r.NextDouble() * Math.PI * 2,
                        Rotation = r.NextDouble() * 360,
                        RotationSpeed = (r.NextDouble() - 0.5) * 38,
                        Swing = 8 + r.NextDouble() * 14,
                        SwingSpeed = 0.4 + r.NextDouble() * 0.6,
                        EdgeFade = 42 + r.NextDouble() * 24,
                        Depth = 0.55 + r.NextDouble() * 0.8,
                        Brush = StarBrush(color, 0.72 + r.NextDouble() * 0.2),
                        GlowBrush = RadialGlow(color, 0.18 + r.NextDouble() * 0.05)
                    });
                }
                break;

            case FestivalDecoration.StarMoon:
                var moonColor = At(0);
                state.MoonBrush = LinearSheen(moonColor, 0.86, 0.48, 0.18);
                state.MoonGlowBrush = RadialGlow(moonColor, 0.16);
                state.MoonHaloBrush = RadialGlow(moonColor, 0.07);

                for (var i = 0; i < Count(28); i++)
                {
                    var color = At(r.Next(palette.Count));
                    var size = 1.0 + r.NextDouble() * 2.1;
                    var sparkle = size > 2.25 && r.NextDouble() < 0.4;

                    state.Particles.Add(new Particle
                    {
                        X = 0.04 + r.NextDouble() * 0.92,
                        Y = 0.06 + r.NextDouble() * 0.80,
                        Size = size,
                        Sway = 0.004 + r.NextDouble() * 0.008,
                        SwaySpeed = 0.3 + r.NextDouble() * 0.4,
                        Phase = r.NextDouble() * Math.PI * 2,
                        TwinkleSpeed = 0.6 + r.NextDouble() * 1.8,
                        Depth = 0.3 + r.NextDouble() * 0.8,
                        Shape = sparkle ? 1 : 0,
                        Brush = RadialCore(color, 0.92),
                        GlowBrush = RadialGlow(color, 0.18),
                        Pen = sparkle ? MakePen(color, 0.55, 0.8) : null
                    });
                }
                break;
        }

        // 让更「近」的粒子后画，叠在远景之上，层次更自然
        state.Particles.Sort((left, right) => left.Depth.CompareTo(right.Depth));
        return state;
    }

    // ————— 绘制 —————

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 1 || ActualHeight <= 1) return;

        var w = ActualWidth;
        var h = ActualHeight;

        if (_outgoing is not null && _transition < 1)
        {
            var alpha = 1 - Smooth01(_transition);
            if (alpha > 0.002) DrawState(dc, _outgoing, alpha, w, h);
        }

        if (_state is not null)
        {
            var alpha = _outgoing is null ? 1 : Smooth01(_transition);
            if (alpha > 0.002) DrawState(dc, _state, alpha, w, h);
        }
    }

    private void DrawState(DrawingContext dc, RenderState state, double opacity, double w, double h)
    {
        var scale = ScaleFor(w, h);
        var t = _time;

        dc.PushOpacity(opacity);

        switch (state.Decoration)
        {
            case FestivalDecoration.Snow:
                DrawSnow(dc, state, t, w, h, scale);
                break;

            case FestivalDecoration.Lantern:
                DrawLanterns(dc, state, t, w, h, scale);
                break;

            case FestivalDecoration.Petal:
                DrawPetals(dc, state, t, w, h, scale);
                break;

            case FestivalDecoration.Leaf:
                DrawLeaves(dc, state, t, w, h, scale);
                break;

            case FestivalDecoration.Rain:
                DrawRain(dc, state, t, w, h, scale);
                break;

            case FestivalDecoration.Confetti:
                DrawConfetti(dc, state, t, w, h, scale);
                break;

            case FestivalDecoration.StarShower:
                DrawStarShower(dc, state, t, w, h, scale);
                break;

            case FestivalDecoration.StarMoon:
                DrawStarMoon(dc, state, t, w, h, scale);
                break;
        }

        dc.Pop();
    }

    private void DrawSnow(DrawingContext dc, RenderState state, double t, double w, double h, double scale)
    {
        var margin = 30 * scale;

        foreach (var p in state.Particles)
        {
            var cycle = CycleOf(p, t);
            var y = cycle * (h + margin * 2) - margin + _pointerY * 3.4 * p.Depth * scale;
            var fade = EdgeFade(y, h, p.EdgeFade * scale);
            if (fade <= 0.001) continue;

            var x = SwayX(p, t, w, scale, 0.004);
            var s = p.Size * scale;

            dc.PushOpacity(fade);

            if (p.Shape == 1 && p.CrystalPen is not null)
            {
                var angle = p.Rotation + t * p.RotationSpeed;
                dc.PushTransform(new TranslateTransform(x, y));
                dc.PushTransform(new RotateTransform(angle));

                if (p.GlowBrush is not null)
                    dc.DrawEllipse(p.GlowBrush, null, new Point(0, 0), s * 3.4, s * 3.4);

                var arm = s * 2.15;
                var pen = p.CrystalPen;

                for (var k = 0; k < 6; k++)
                {
                    var a = k * Math.PI / 3;
                    var dx = Math.Cos(a);
                    var dy = Math.Sin(a);
                    dc.DrawLine(pen, new Point(0, 0), new Point(dx * arm, dy * arm));

                    var bx = dx * arm * 0.56;
                    var by = dy * arm * 0.56;
                    var branch = arm * 0.34;
                    var a1 = a + 0.72;
                    var a2 = a - 0.72;
                    dc.DrawLine(pen, new Point(bx, by),
                        new Point(bx + Math.Cos(a1) * branch, by + Math.Sin(a1) * branch));
                    dc.DrawLine(pen, new Point(bx, by),
                        new Point(bx + Math.Cos(a2) * branch, by + Math.Sin(a2) * branch));
                }

                if (p.Brush is not null)
                    dc.DrawEllipse(p.Brush, null, new Point(0, 0), s * 0.7, s * 0.7);

                dc.Pop();
                dc.Pop();
            }
            else
            {
                if (p.GlowBrush is not null)
                    dc.DrawEllipse(p.GlowBrush, null, new Point(x, y), s * 3.0, s * 3.0);

                if (p.Brush is not null)
                    dc.DrawEllipse(p.Brush, null, new Point(x, y), s, s);
            }

            dc.Pop();
        }
    }

    private void DrawLanterns(DrawingContext dc, RenderState state, double t, double w, double h, double scale)
    {
        var margin = 56 * scale;

        foreach (var p in state.Particles)
        {
            var cycle = CycleOf(p, t);
            var y = cycle * (h + margin * 2) - margin + _pointerY * 3.2 * p.Depth * scale;
            var fade = EdgeFade(y, h, p.EdgeFade * scale);
            if (fade <= 0.001) continue;

            var x = SwayX(p, t, w, scale, 0.0042);
            var angle = Math.Sin(t * p.RotationSpeed + p.Phase) * p.Rotation + _pointerX * 1.8 * p.Depth;
            var bodyW = p.Size * 0.84 * scale;
            var bodyH = p.Size * scale;
            var capW = bodyW * 0.54;
            var capH = bodyH * 0.13;
            var pivotY = -bodyH * 0.86;

            dc.PushOpacity(fade);
            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle, 0, pivotY));

            if (p.ShadowBrush is not null)
                dc.DrawEllipse(p.ShadowBrush, null, new Point(bodyW * 0.14, bodyH * 0.12),
                    bodyW * 0.78, bodyH * 0.82);

            if (p.GlowBrush is not null)
                dc.DrawEllipse(p.GlowBrush, null, new Point(0, 0), bodyW * 1.5, bodyH * 1.35);

            if (p.Pen is not null)
                dc.DrawLine(p.Pen, new Point(0, pivotY), new Point(0, -bodyH * 0.5 - capH * 0.15));

            if (p.Brush2 is not null)
            {
                dc.DrawRoundedRectangle(p.Brush2, null,
                    new Rect(-capW / 2, -bodyH / 2 - capH * 0.55, capW, capH), capH * 0.35, capH * 0.35);
                dc.DrawRoundedRectangle(p.Brush2, null,
                    new Rect(-capW / 2, bodyH / 2 - capH * 0.45, capW, capH), capH * 0.35, capH * 0.35);
            }

            if (p.Brush is not null)
                dc.DrawRoundedRectangle(p.Brush, p.Pen,
                    new Rect(-bodyW / 2, -bodyH / 2, bodyW, bodyH), bodyW * 0.44, bodyW * 0.44);

            if (p.Pen2 is not null)
            {
                dc.DrawEllipse(null, p.Pen2, new Point(0, 0), bodyW * 0.27, bodyH * 0.43);
                dc.DrawEllipse(null, p.Pen2, new Point(0, 0), bodyW * 0.12, bodyH * 0.43);
            }

            if (p.HighlightBrush is not null)
                dc.DrawEllipse(p.HighlightBrush, null, new Point(-bodyW * 0.20, -bodyH * 0.18),
                    bodyW * 0.15, bodyH * 0.25);

            if (p.Pen is not null)
            {
                var tasselTop = bodyH / 2 + capH * 0.5;
                var tasselBottom = tasselTop + bodyH * 0.34;
                dc.DrawLine(p.Pen, new Point(0, tasselTop), new Point(0, tasselBottom));
                dc.DrawLine(p.Pen, new Point(-bodyW * 0.07, tasselTop + bodyH * 0.06),
                    new Point(-bodyW * 0.10, tasselBottom - bodyH * 0.03));
                dc.DrawLine(p.Pen, new Point(bodyW * 0.07, tasselTop + bodyH * 0.06),
                    new Point(bodyW * 0.10, tasselBottom - bodyH * 0.03));
            }

            dc.Pop();
            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawPetals(DrawingContext dc, RenderState state, double t, double w, double h, double scale)
    {
        var margin = 30 * scale;

        foreach (var p in state.Particles)
        {
            var cycle = CycleOf(p, t);
            var y = cycle * (h + margin * 2) - margin + _pointerY * 3.4 * p.Depth * scale;
            var fade = EdgeFade(y, h, p.EdgeFade * scale);
            if (fade <= 0.001) continue;

            var x = SwayX(p, t, w, scale, 0.0042);
            var angle = p.Rotation + t * p.RotationSpeed + Math.Sin(t * p.SwingSpeed + p.Phase) * p.Swing;
            var flip = TumbleOf(p, t);
            var s = p.Size * scale;

            dc.PushOpacity(fade);
            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle));
            dc.PushTransform(new ScaleTransform(s * flip, s));

            if (p.Brush is not null)
                dc.DrawGeometry(p.Brush, null, PetalGeometry);

            if (p.Pen is not null)
                dc.DrawLine(p.Pen, new Point(0, -0.78), new Point(0, 0.72));

            dc.Pop();
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawLeaves(DrawingContext dc, RenderState state, double t, double w, double h, double scale)
    {
        var margin = 30 * scale;

        foreach (var p in state.Particles)
        {
            var cycle = CycleOf(p, t);
            var y = cycle * (h + margin * 2) - margin + _pointerY * 3.4 * p.Depth * scale;
            var fade = EdgeFade(y, h, p.EdgeFade * scale);
            if (fade <= 0.001) continue;

            var x = SwayX(p, t, w, scale, 0.0042);
            var angle = p.Rotation + t * p.RotationSpeed + Math.Sin(t * p.SwingSpeed + p.Phase) * p.Swing;
            var flip = TumbleOf(p, t);
            var s = p.Size * scale;

            dc.PushOpacity(fade);
            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle));
            dc.PushTransform(new ScaleTransform(s * flip, s));

            if (p.Brush is not null)
                dc.DrawGeometry(p.Brush, null, LeafGeometry);

            if (p.Pen is not null)
                dc.DrawGeometry(null, p.Pen, LeafVeinGeometry);

            dc.Pop();
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawRain(DrawingContext dc, RenderState state, double t, double w, double h, double scale)
    {
        var margin = 30 * scale;

        foreach (var p in state.Particles)
        {
            var cycle = CycleOf(p, t);
            var y = cycle * (h + margin * 2) - margin + _pointerY * 3.0 * p.Depth * scale;
            var fade = EdgeFade(y, h, p.EdgeFade * scale);
            if (fade <= 0.001) continue;

            var x = (p.X + _pointerX * 0.004 * p.Depth) * w + _pointerX * 4.2 * p.Depth * scale;
            var length = p.Size * scale;
            var slant = length * 0.22 + _pointerX * 1.4 * p.Depth * scale;
            var start = new Point(x, y);
            var mid = new Point(x - slant * 0.42, y + length * 0.55);
            var end = new Point(x - slant, y + length);

            dc.PushOpacity(fade);

            if (p.Pen is not null)
                dc.DrawLine(p.Pen, start, mid);

            if (p.Pen2 is not null)
                dc.DrawLine(p.Pen2, mid, end);

            dc.Pop();
        }
    }

    private void DrawConfetti(DrawingContext dc, RenderState state, double t, double w, double h, double scale)
    {
        var margin = 30 * scale;

        foreach (var p in state.Particles)
        {
            var cycle = CycleOf(p, t);
            var y = cycle * (h + margin * 2) - margin + _pointerY * 3.6 * p.Depth * scale;
            var fade = EdgeFade(y, h, p.EdgeFade * scale);
            if (fade <= 0.001) continue;

            var x = SwayX(p, t, w, scale, 0.0045);
            var angle = p.Rotation + t * p.RotationSpeed + Math.Sin(t * p.SwingSpeed + p.Phase) * p.Swing;
            var flutter = 0.42 + 0.58 * Math.Abs(Math.Cos(t * p.TumbleSpeed + p.Phase * 1.3));
            var s = p.Size * scale;

            dc.PushOpacity(fade);
            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle));

            if (p.Brush is not null)
            {
                if (p.Shape == 0)
                {
                    var width = s;
                    var height = Math.Max(1.3, s * 0.42 * flutter);
                    dc.DrawRoundedRectangle(p.Brush, null, new Rect(-width / 2, -height / 2, width, height), 1.2, 1.2);
                }
                else if (p.Shape == 1)
                {
                    var width = s * 1.48;
                    var height = Math.Max(1.1, s * 0.21 * flutter);
                    dc.DrawRoundedRectangle(p.Brush, null, new Rect(-width / 2, -height / 2, width, height), 1.1, 1.1);
                }
                else
                {
                    var rx = s * 0.34;
                    var ry = Math.Max(0.8, rx * 0.72 * flutter);
                    dc.DrawEllipse(p.Brush, null, new Point(0, 0), rx, ry);
                }
            }

            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawStarShower(DrawingContext dc, RenderState state, double t, double w, double h, double scale)
    {
        var margin = 30 * scale;

        foreach (var p in state.Particles)
        {
            var cycle = CycleOf(p, t);
            var y = cycle * (h + margin * 2) - margin + _pointerY * 3.4 * p.Depth * scale;
            var fade = EdgeFade(y, h, p.EdgeFade * scale);
            if (fade <= 0.001) continue;

            var x = SwayX(p, t, w, scale, 0.0042);
            var angle = p.Rotation + t * p.RotationSpeed + Math.Sin(t * p.SwingSpeed + p.Phase) * p.Swing;
            var s = p.Size * scale;

            dc.PushOpacity(fade);

            if (p.GlowBrush is not null)
                dc.DrawEllipse(p.GlowBrush, null, new Point(x, y), s * 2.4, s * 2.4);

            dc.PushTransform(new TranslateTransform(x, y));
            dc.PushTransform(new RotateTransform(angle));
            dc.PushTransform(new ScaleTransform(s, s));

            if (p.Brush is not null)
                dc.DrawGeometry(p.Brush, null, StarGeometry);

            dc.Pop();
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }
    }

    private void DrawStarMoon(DrawingContext dc, RenderState state, double t, double w, double h, double scale)
    {
        if (state.MoonBrush is not null)
        {
            var radius = Math.Clamp(Math.Min(w, h) * 0.052, 26, 44);
            var mx = w * 0.855 + _pointerX * -5.2 * scale;
            var my = h * 0.235 + _pointerY * -3.4 * scale;
            var pulse = 0.92 + 0.08 * Math.Sin(t * 0.6);

            dc.PushOpacity(pulse);

            if (state.MoonHaloBrush is not null)
                dc.DrawEllipse(state.MoonHaloBrush, null, new Point(mx, my), radius * 2.8, radius * 2.8);

            if (state.MoonGlowBrush is not null)
                dc.DrawEllipse(state.MoonGlowBrush, null, new Point(mx, my), radius * 1.9, radius * 1.9);

            dc.PushTransform(new TranslateTransform(mx, my));
            dc.PushTransform(new RotateTransform(-25 + Math.Sin(t * 0.3) * 2.5));
            dc.PushTransform(new ScaleTransform(radius, radius));
            dc.DrawGeometry(state.MoonBrush, null, CrescentGeometry);
            dc.Pop();
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        foreach (var p in state.Particles)
        {
            var x = (p.X + Math.Sin(t * p.SwaySpeed + p.Phase) * p.Sway) * w
                    + _pointerX * 3.0 * p.Depth * scale;
            var y = p.Y * h + _pointerY * 2.2 * p.Depth * scale;
            var twinkle = 0.5 + 0.5 * Math.Sin(t * p.TwinkleSpeed + p.Phase);
            var alpha = 0.20 + 0.64 * twinkle;
            var s = p.Size * scale;

            dc.PushOpacity(alpha);

            if (p.GlowBrush is not null)
                dc.DrawEllipse(p.GlowBrush, null, new Point(x, y), s * 2.6, s * 2.6);

            if (p.Shape == 1 && p.Pen is not null)
            {
                var arm = s * 2.4;
                var pen = p.Pen;
                dc.DrawLine(pen, new Point(x - arm, y), new Point(x + arm, y));
                dc.DrawLine(pen, new Point(x, y - arm), new Point(x, y + arm));
            }

            if (p.Brush is not null)
                dc.DrawEllipse(p.Brush, null, new Point(x, y), s, s);

            dc.Pop();
        }
    }

    // ————— 运动与工具 —————

    /// <summary>纵向进度：在匀速上叠一层很小的呼吸感，导数始终与 Speed 同号，不会出现倒流。</summary>
    private static double CycleOf(Particle p, double t)
    {
        var wave = p.Speed * 0.14 / p.DriftSpeed * Math.Sin(t * p.DriftSpeed + p.Phase * 1.31);
        return Wrap01(p.Y + t * p.Speed + wave);
    }

    /// <summary>横向摆动：主摆 + 次摆两个频率叠加，再叠一点鼠标风感。</summary>
    private double SwayX(Particle p, double t, double w, double scale, double windFactor)
    {
        var sway = Math.Sin(t * p.SwaySpeed + p.Phase) * p.Sway
                   + Math.Sin(t * p.Sway2Speed + p.Phase * 1.7 + 1.1) * p.Sway2;
        var wind = _pointerX * windFactor * p.Depth;
        return (p.X + sway + wind) * w + _pointerX * 5.0 * p.Depth * scale;
    }

    /// <summary>3D 翻面角度：禁止完全压成 0，避免花瓣 / 叶片 / 纸屑瞬间消失再跳出。</summary>
    private static double TumbleOf(Particle p, double t)
    {
        var value = Math.Cos(t * p.TumbleSpeed + p.Phase * 1.27);
        if (Math.Abs(value) < 0.36) return value < 0 ? -0.36 : 0.36;
        return value;
    }

    /// <summary>窗口上下边缘的淡入淡出，粒子在不可见时完成循环回卷，避免生硬跳变。</summary>
    private static double EdgeFade(double y, double h, double fade)
    {
        if (fade <= 0) return 1;

        var enter = Math.Clamp(y / fade, 0, 1);
        var leave = Math.Clamp((h - y) / fade, 0, 1);
        var value = Math.Min(enter, leave);
        return value * value * (3 - 2 * value);
    }

    /// <summary>把数值卷回 [0,1)，负数也能正确处理（灯笼往上飘时 Speed 为负）。</summary>
    private static double Wrap01(double value) => value - Math.Floor(value);

    /// <summary>按窗口短边做温和的尺寸缩放：最小窗口不显得拥挤，最大化不显得夸张。</summary>
    private static double ScaleFor(double w, double h)
        => Math.Clamp(Math.Min(w, h) / ReferenceSize, 0.86, 1.30);

    private static double Smooth01(double value)
    {
        value = Math.Clamp(value, 0, 1);
        return value * value * (3 - 2 * value);
    }

    private static Color Adapt(Color color, bool dark)
    {
        if (dark) return Mix(color, Colors.White, 0.08);

        // 浅色主题里纯白 / 淡雪色容易糊进背景，亮度越高压得越深一点，保持可见但不抢眼
        var luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255d;
        var amount = luminance > 0.72 ? 0.46 : 0.28;
        return Mix(color, Color.FromRgb(0x2B, 0x32, 0x42), amount);
    }

    private static Color Mix(Color a, Color b, double amount)
        => Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * amount),
            (byte)Math.Round(a.G + (b.G - a.G) * amount),
            (byte)Math.Round(a.B + (b.B - a.B) * amount));

    private static Color WithAlpha(Color color, double alpha)
        => Color.FromArgb(
            (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B);

    /// <summary>柔和径向光晕：中心亮、边缘完全透明，用来做发光和柔光层。</summary>
    private static Brush RadialGlow(Color color, double alpha)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, alpha), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, alpha * 0.42), 0.55));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>雪花 / 星点的核心：中间偏亮、边缘渐隐，比纯色圆点更细腻。</summary>
    private static Brush RadialCore(Color color, double alpha)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop(WithAlpha(Mix(color, Colors.White, 0.25), alpha), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, alpha * 0.86), 0.58));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, alpha * 0.30), 0.88));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>从左上高光过渡到右下暗部的线性渐变，给花瓣 / 叶片 / 灯笼 / 纸屑做体积感。</summary>
    private static Brush LinearSheen(Color color, double alpha, double lightAmount, double darkAmount)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.12, 0),
            EndPoint = new Point(0.88, 1)
        };
        brush.GradientStops.Add(new GradientStop(
            WithAlpha(Mix(color, Colors.White, lightAmount), Math.Min(1, alpha + 0.16)), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, alpha), 0.5));
        brush.GradientStops.Add(new GradientStop(
            WithAlpha(Mix(color, Colors.Black, darkAmount), alpha * 0.92), 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>五角星用的径向渐变，中心提亮、边缘压暗，像有一点金属反光。</summary>
    private static Brush StarBrush(Color color, double alpha)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.42, 0.38),
            GradientOrigin = new Point(0.42, 0.38),
            RadiusX = 0.62,
            RadiusY = 0.62
        };
        brush.GradientStops.Add(new GradientStop(
            WithAlpha(Mix(color, Colors.White, 0.5), alpha), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, alpha * 0.95), 0.55));
        brush.GradientStops.Add(new GradientStop(
            WithAlpha(Mix(color, Colors.Black, 0.28), alpha * 0.72), 1));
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

    private static Brush MakeBrush(Color color, double alpha)
    {
        var brush = new SolidColorBrush(WithAlpha(color, alpha));
        brush.Freeze();
        return brush;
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

    private static Geometry BuildPetal()
    {
        var geometry = new StreamGeometry();

        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, -1), isFilled: true, isClosed: true);
            ctx.BezierTo(new Point(0.56, -0.72), new Point(0.68, -0.12), new Point(0.46, 0.34), true, false);
            ctx.BezierTo(new Point(0.30, 0.70), new Point(0.10, 0.96), new Point(0, 1), true, false);
            ctx.BezierTo(new Point(-0.10, 0.96), new Point(-0.30, 0.70), new Point(-0.46, 0.34), true, false);
            ctx.BezierTo(new Point(-0.68, -0.12), new Point(-0.56, -0.72), new Point(0, -1), true, false);
        }

        geometry.Freeze();
        return geometry;
    }

    private static Geometry BuildLeaf()
    {
        var geometry = new StreamGeometry();

        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, -1), isFilled: true, isClosed: true);
            ctx.BezierTo(new Point(0.28, -0.82), new Point(0.56, -0.38), new Point(0.52, 0.04), true, false);
            ctx.BezierTo(new Point(0.48, 0.48), new Point(0.22, 0.84), new Point(0, 1), true, false);
            ctx.BezierTo(new Point(-0.22, 0.84), new Point(-0.48, 0.48), new Point(-0.52, 0.04), true, false);
            ctx.BezierTo(new Point(-0.56, -0.38), new Point(-0.28, -0.82), new Point(0, -1), true, false);
        }

        geometry.Freeze();
        return geometry;
    }

    private static Geometry BuildLeafVeins()
    {
        var geometry = new StreamGeometry();

        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(0, -0.82), isFilled: false, isClosed: false);
            ctx.LineTo(new Point(0, 0.86), true, false);

            foreach (var y in new[] { -0.36, 0.02, 0.40 })
            {
                ctx.BeginFigure(new Point(0, y), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(0.30, y - 0.22), true, false);
                ctx.BeginFigure(new Point(0, y), isFilled: false, isClosed: false);
                ctx.LineTo(new Point(-0.30, y - 0.22), true, false);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    private sealed class RenderState
    {
        public required FestivalDefinition Definition { get; init; }

        public FestivalDecoration Decoration { get; init; }

        public List<Particle> Particles { get; init; } = [];

        public Brush? MoonBrush { get; set; }

        public Brush? MoonGlowBrush { get; set; }

        public Brush? MoonHaloBrush { get; set; }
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
        public double Sway2;
        public double Sway2Speed;
        public double DriftSpeed = 1;
        public double Rotation;
        public double RotationSpeed;
        public double Swing;
        public double SwingSpeed = 1;
        public double TumbleSpeed;
        public double TwinkleSpeed = 1;
        public double EdgeFade = 42;
        public double Depth = 1;
        public int Shape;

        public Brush? Brush;
        public Brush? Brush2;
        public Brush? GlowBrush;
        public Brush? ShadowBrush;
        public Brush? HighlightBrush;
        public Pen? Pen;
        public Pen? Pen2;
        public Pen? CrystalPen;
    }
}
