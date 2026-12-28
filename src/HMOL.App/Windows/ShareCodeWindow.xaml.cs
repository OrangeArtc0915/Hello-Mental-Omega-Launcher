using System.Windows;
using System.Windows.Controls;
using HMOL.Core.Localization;

namespace HMOL.App.Windows;

/// <summary>展示分享码的通用窗口：只读文本框 + 一键复制。</summary>
public partial class ShareCodeWindow : Window
{
    public ShareCodeWindow(string title, string message, string code, string hint = "")
    {
        InitializeComponent();

        Title = title;
        Card.Title = title;

        LabMessage.Text = message;
        TxtCode.Text = code;

        LabHint.Text = hint;
        LabHint.Visibility = string.IsNullOrWhiteSpace(hint) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>显示分享码窗口。</summary>
    public static void Show(Window? owner, string title, string message, string code, string hint = "")
    {
        var window = new ShareCodeWindow(title, message, code, hint);
        if (owner is not null) window.Owner = owner;

        window.ShowDialog();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TxtCode.Text);
            LabCopied.SetResourceReference(TextBlock.ForegroundProperty, "Status.Success");
            LabCopied.Text = Loc.T("已复制到剪贴板。");
            LabCopied.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            LabCopied.SetResourceReference(TextBlock.ForegroundProperty, "Status.Danger");
            LabCopied.Text = Loc.F("复制失败：{0}", ex.Message);
            LabCopied.Visibility = Visibility.Visible;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
