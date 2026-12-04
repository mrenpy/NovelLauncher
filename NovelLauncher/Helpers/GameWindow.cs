using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NovelLauncher.Helpers;

/// <summary>
/// Окно запущенной игры: вернуть ему фокус из окна-компаньона и удержать
/// окно-компаньон над ним.
/// </summary>
public static class GameWindow
{
    /// <summary>
    /// Делает окно игры активным. Работает, пока активно наше окно: Windows
    /// разрешает передавать фокус только процессу, у которого он сейчас есть.
    /// </summary>
    public static bool Activate(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            var hwnd = process.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return false;
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            return SetForegroundWindow(hwnd);
        }
        catch
        {
            return false; // игра уже закрылась
        }
    }

    /// <summary>
    /// Возвращает окно <paramref name="window"/> наверх, если его закрыло окно игры,
    /// и не трогает фокус. Нужно для полноэкранных игр: Ren'Py (SDL), получив фокус,
    /// сам встаёт «поверх всех окон» и прячет под собой закреплённое окно-компаньон.
    /// </summary>
    /// <returns>true — окно было закрыто игрой и поднято.</returns>
    public static bool KeepAbove(IntPtr window, int gamePid)
    {
        if (!OperatingSystem.IsWindows() || window == IntPtr.Zero) return false;
        try
        {
            // Выше нас по Z-порядку обычно никого или пара системных окон; предел —
            // от зацикливания, если порядок окон меняется прямо во время обхода.
            var above = GetWindow(window, GwHwndPrev);
            for (var i = 0; above != IntPtr.Zero && i < 200; i++)
            {
                if (IsWindowVisible(above))
                {
                    GetWindowThreadProcessId(above, out var pid);
                    if (pid == (uint)gamePid)
                        return SetWindowPos(window, HwndTopmost, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
                }
                above = GetWindow(above, GwHwndPrev);
            }
        }
        catch
        {
            // окно уже закрыто
        }
        return false;
    }

    private const int SwRestore = 9;
    private const uint GwHwndPrev = 3;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
