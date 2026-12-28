using System.Runtime.InteropServices;
using HMOL.Core.App;

namespace HMOL.App.Interop;

/// <summary>系统级热键注册（RegisterHotKey）。只在主窗口句柄有效期间注册，窗口关闭时注销。</summary>
internal static class GlobalHotkeys
{
    public const int WmHotkey = 0x0312;

    private const uint ModNoRepeat = 0x4000;

    /// <summary>显示主窗口的热键注册 Id。</summary>
    public const int IdShowWindow = 0x484D;

    /// <summary>启动 / 停止当前游戏的热键注册 Id。</summary>
    public const int IdToggleGame = 0x484E;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>按用户配置的快捷键组合注册全局热键。</summary>
    public static bool Register(IntPtr handle, int id, HotkeyBinding binding)
        => TryRegister(handle, id, binding.Modifiers | ModNoRepeat, binding.VirtualKey);

    public static void Unregister(IntPtr handle, int id)
    {
        if (handle == IntPtr.Zero) return;

        try { UnregisterHotKey(handle, id); }
        catch { /* 注销失败不影响退出 */ }
    }

    private static bool TryRegister(IntPtr handle, int id, uint modifiers, uint vk)
    {
        if (handle == IntPtr.Zero) return false;

        try { return RegisterHotKey(handle, id, modifiers, vk); }
        catch { return false; }
    }
}
