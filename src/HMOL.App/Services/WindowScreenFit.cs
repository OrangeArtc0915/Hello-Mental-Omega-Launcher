using System.Windows;

namespace HMOL.App.Services;

/// <summary>
/// 把窗口限制在当前屏幕工作区内，避免低分辨率 / 高 DPI 缩放下窗口超出屏幕、底部按钮看不见。
/// </summary>
internal static class WindowScreenFit
{
    private const double HorizontalMargin = 24;
    private const double VerticalMargin = 48;

    public static Rect WorkArea => SystemParameters.WorkArea;

    /// <summary>
    /// 限制窗口最大尺寸并把过大的初始尺寸收进工作区。
    /// 对 SizeToContent 窗口只设置 MaxWidth/MaxHeight，内容超过时由内部 ScrollViewer 滚动。
    /// </summary>
    public static void Fit(Window window)
    {
        if (window is null) return;

        var area = SystemParameters.WorkArea;
        var maxWidth = Math.Max(320, area.Width - HorizontalMargin);
        var maxHeight = Math.Max(240, area.Height - VerticalMargin);

        if (window.MinWidth > maxWidth) window.MinWidth = maxWidth;
        if (window.MinHeight > maxHeight) window.MinHeight = maxHeight;

        if (window.SizeToContent == SizeToContent.Manual)
        {
            if (!double.IsNaN(window.Width) && window.Width > maxWidth)
                window.Width = Math.Max(window.MinWidth, maxWidth);
            if (!double.IsNaN(window.Height) && window.Height > maxHeight)
                window.Height = Math.Max(window.MinHeight, maxHeight);
        }
        else
        {
            window.MaxWidth = Math.Min(double.IsNaN(window.MaxWidth) ? maxWidth : window.MaxWidth, maxWidth);
            window.MaxHeight = Math.Min(double.IsNaN(window.MaxHeight) ? maxHeight : window.MaxHeight, maxHeight);
            if (!double.IsNaN(window.Width) && window.Width > maxWidth) window.Width = maxWidth;
            if (!double.IsNaN(window.Height) && window.Height > maxHeight) window.Height = maxHeight;
        }
    }

    /// <summary>
    /// Loaded 之后再修正一次位置：窗口缩小后如果仍在屏幕外，就重新居中到 Owner 或屏幕。
    /// 仅调整正常状态窗口；最大化 / 最小化交给系统。
    /// </summary>
    public static void FitAndRecenter(Window window)
    {
        if (window is null) return;

        Fit(window);

        if (!window.IsLoaded || window.WindowState != WindowState.Normal) return;

        var area = SystemParameters.WorkArea;
        var width = window.ActualWidth > 0 ? window.ActualWidth : window.Width;
        var height = window.ActualHeight > 0 ? window.ActualHeight : window.Height;
        if (double.IsNaN(width) || double.IsNaN(height) || width <= 0 || height <= 0) return;

        var overlapsPrimary =
            window.Left < area.Right && window.Left + width > area.Left &&
            window.Top < area.Bottom && window.Top + height > area.Top;

        var offScreen = window.Left < area.Left - 1 || window.Top < area.Top - 1 ||
                        window.Left + width > area.Right + 1 || window.Top + height > area.Bottom + 1;

        if (!offScreen) return;
        if (!overlapsPrimary) return; // 多屏时副屏窗口不强行拉回主屏，交给 CenterOwner

        var owner = window.Owner;
        if (owner is { IsLoaded: true, WindowState: WindowState.Normal })
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = owner.Left + (owner.ActualWidth - width) / 2;
            window.Top = owner.Top + (owner.ActualHeight - height) / 2;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = area.Left + (area.Width - width) / 2;
            window.Top = area.Top + (area.Height - height) / 2;
        }

        if (window.Left < area.Left) window.Left = area.Left;
        if (window.Top < area.Top) window.Top = area.Top;
        if (window.Left + width > area.Right) window.Left = Math.Max(area.Left, area.Right - width);
        if (window.Top + height > area.Bottom) window.Top = Math.Max(area.Top, area.Bottom - height);
    }
}
