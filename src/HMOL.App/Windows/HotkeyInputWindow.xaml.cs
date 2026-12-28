using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HMOL.Core.App;
using HMOL.Core.Localization;

namespace HMOL.App.Windows;

/// <summary>全局快捷键录入窗：直接按下组合键即可录制，支持 Ctrl / Alt / Shift / Win + 字母 / 数字 / F1-F24。</summary>
public partial class HotkeyInputWindow : Window
{
    private HotkeyBinding? _binding;

    public HotkeyInputWindow(string title, string message, string hint, string? initialKey = null)
    {
        InitializeComponent();

        Title = title;
        Card.Title = title;

        LabMessage.Text = message;
        LabHint.Text = hint;
        LabHint.Visibility = string.IsNullOrWhiteSpace(hint) ? Visibility.Collapsed : Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(initialKey))
        {
            LabPreview.Text = initialKey;
            LabPreview.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        }
        else
        {
            LabPreview.SetResourceReference(TextBlock.ForegroundProperty, "Text.Tertiary");
        }

        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            Keyboard.Focus(this);
        };
    }

    /// <summary>录制到的快捷键；点「确定」后有效。</summary>
    public HotkeyBinding? Binding => _binding;

    /// <summary>打开录入窗，返回用户录制的快捷键（取消为 null）。</summary>
    public static HotkeyBinding? Ask(Window? owner, string title, string message, string hint, string? initialKey = null)
    {
        var window = new HotkeyInputWindow(title, message, hint, initialKey);
        if (owner is not null) window.Owner = owner;

        return window.ShowDialog() == true ? window.Binding : null;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // 纯修饰键本身不算完整快捷键，继续等主按键
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None)
        {
            e.Handled = true;
            return;
        }

        var modifiers = Keyboard.Modifiers;
        uint bits = 0;

        if ((modifiers & ModifierKeys.Control) != 0) bits |= HotkeyBinding.ModControl;
        if ((modifiers & ModifierKeys.Alt) != 0) bits |= HotkeyBinding.ModAlt;
        if ((modifiers & ModifierKeys.Shift) != 0) bits |= HotkeyBinding.ModShift;
        if ((modifiers & ModifierKeys.Windows) != 0) bits |= HotkeyBinding.ModWin;

        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);

        if (!HotkeyBinding.TryCreate(bits, virtualKey, out var binding, out var error) || binding is null)
        {
            ShowError(error);
            e.Handled = true;
            return;
        }

        _binding = binding;
        LabPreview.Text = binding.Display;
        LabPreview.SetResourceReference(TextBlock.ForegroundProperty, "Accent.Base");
        LabError.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (_binding is null)
        {
            ShowError(Loc.T("请先按下快捷键组合。"));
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
