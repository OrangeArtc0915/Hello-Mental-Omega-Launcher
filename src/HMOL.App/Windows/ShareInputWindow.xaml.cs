using System.Windows;
using System.Windows.Controls;

namespace HMOL.App.Windows;

/// <summary>
/// 多行分享码输入窗。校验交给调用方传入的委托，校验不过时留在窗口里显示原因；
/// 自带「从剪贴板粘贴」按钮，省得用户手动长按复制。
/// </summary>
public partial class ShareInputWindow : Window
{
    private readonly Func<string, string?>? _validate;

    public ShareInputWindow(string title, string message, string hint = "", Func<string, string?>? validate = null)
    {
        InitializeComponent();

        Title = title;
        Card.Title = title;

        _validate = validate;
        LabMessage.Text = message;
        LabHint.Text = hint;
        LabHint.Visibility = string.IsNullOrWhiteSpace(hint) ? Visibility.Collapsed : Visibility.Visible;

        Loaded += (_, _) => TxtValue.Focus();
    }

    /// <summary>用户粘贴 / 输入的内容，点「确定」后有效。</summary>
    public string Value => TxtValue.Text?.Trim() ?? string.Empty;

    /// <summary>显示输入窗，返回用户输入的内容（取消或关闭为 null）。</summary>
    public static string? Ask(Window? owner, string title, string message, string hint = "",
        Func<string, string?>? validate = null)
    {
        var window = new ShareInputWindow(title, message, hint, validate);
        if (owner is not null) window.Owner = owner;

        return window.ShowDialog() == true ? window.Value : null;
    }

    private void OnValueChanged(object sender, TextChangedEventArgs e) => ClearError();

    private void ClearError()
    {
        if (LabError is null) return;

        LabError.Visibility = Visibility.Collapsed;
        BtnOk.IsEnabled = true;
    }

    private void OnPasteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowError(Core.Localization.Loc.T("剪贴板里没有文本。"));
                return;
            }

            TxtValue.Text = text;
            TxtValue.Focus();
            TxtValue.CaretIndex = TxtValue.Text.Length;
        }
        catch (Exception ex)
        {
            ShowError(Core.Localization.Loc.F("读取剪贴板失败：{0}", ex.Message));
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        var error = _validate?.Invoke(Value);

        if (error is not null)
        {
            ShowError(error);
            return;
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ShowError(string message)
    {
        LabError.Text = message;
        LabError.Visibility = Visibility.Visible;
    }
}
