using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NovelLauncher.Helpers;

/// <summary>
/// Держит закреплённое окно-компаньон на виду у игры, развёрнутой на весь экран.
///
/// Мешают две вещи. Первая — видеодрайвер: окно OpenGL ровно во весь экран, пока
/// оно активно, драйвер выводит монопольно, мимо оконного менеджера. Тогда на
/// экране только игра, хотя по порядку окон закреплённое окно стоит выше (и на
/// снимке экрана оно есть). Драйвер решает это по размеру окна, поэтому окно игры
/// на Ren'Py мы делаем на пиксель выше экрана: картинка та же, вывод — обычный.
/// Вторая — сама игра: старые Ren'Py (SDL2) в полном экране, получив фокус,
/// встают «поверх всех окон». Тогда возвращаем наше окно наверх, фокус не трогаем.
///
/// Вызывается из UI-потока. Окну игры ничего не посылаем синхронно: игра может
/// грузиться или висеть, а наш поток ждать её не должен.
/// </summary>
public sealed class GameWindowKeeper
{
    /// <summary>Игра вернула себе размер «ровно во весь экран» столько раз за минуту — больше не спорим.</summary>
    private const int MaxUndonePerMinute = 5;

    /// <summary>
    /// Сколько ждём, пока игра выполнит просьбу сменить размер, прежде чем повторить.
    /// Больше пяти секунд: после них Windows уже сама говорит, что окно не отвечает.
    /// </summary>
    private const long RequestPatienceMs = 6000;

    /// <summary>Просьб без результата подряд, после которых окно игры оставляем в покое.</summary>
    private const int MaxIgnoredRequests = 3;

    private IntPtr _game;          // окно игры, которое мы увеличили
    private Rect _screen;          // его место «ровно во весь экран»
    private bool _applied;         // увеличенный размер уже видели
    private long _requestedAt;     // когда просили увеличить
    private int _ignored;          // сколько просьб подряд игра не выполнила
    private readonly Queue<long> _undone = new();
    private bool _gaveUp;

    private int _raisedInRow;      // сколько проверок подряд игра оказывалась выше нас
    private bool _saidResized, _saidExclusive, _saidRaised, _saidStuck;

    /// <summary>
    /// Проверяет окно игры и, если нужно, поправляет его размер и порядок окон.
    /// </summary>
    /// <param name="companion">Наше закреплённое окно.</param>
    /// <param name="gamePid">Процесс игры.</param>
    /// <param name="resizable">Игра на Ren'Py: её окно можно сделать на пиксель выше экрана.</param>
    public void Keep(IntPtr companion, int gamePid, bool resizable)
    {
        if (!OperatingSystem.IsWindows() || companion == IntPtr.Zero) return;
        try
        {
            var (game, above) = FindGameWindow(companion, gamePid);
            if (game == IntPtr.Zero)
            {
                // Игра свёрнута или ещё без окна. Если её окно пропало совсем — забываем его.
                if (_game != IntPtr.Zero && !IsWindow(_game)) Forget();
                _raisedInRow = 0;
                return;
            }

            if (_game != IntPtr.Zero && _game != game) Release();
            if (resizable && !_gaveUp) KeepOffExclusive(game);

            if (above)
            {
                var ok = SetWindowPos(companion, HwndTopmost, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
                var error = ok ? 0 : Marshal.GetLastWin32Error();
                _raisedInRow++;
                if (!_saidRaised)
                {
                    _saidRaised = true;
                    AppLog.Info($"Окно-компаньон: игра (PID {gamePid}) встала поверх закреплённого окна — окно возвращено наверх.");
                }
                // Подняли, а через секунду игра снова выше — значит, поднять не получается.
                if (_raisedInRow >= 4 && !_saidStuck)
                {
                    _saidStuck = true;
                    AppLog.Write("WRN", "App",
                        $"Окно-компаньон: игра (PID {gamePid}) снова и снова оказывается поверх закреплённого окна " +
                        $"(окно игры «поверх всех»: {(IsTopmost(game) ? "да" : "нет")}, наше: {(IsTopmost(companion) ? "да" : "нет")}, " +
                        $"SetWindowPos: {(ok ? "успех" : "ошибка " + error)}).", null);
                }
            }
            else
            {
                _raisedInRow = 0;
            }

            // Для разбора жалоб: игра активна, а экран всё равно занят монопольно.
            if (!_saidExclusive && GetForegroundWindow() == game && ScreenIsExclusive()
                && (!resizable || _gaveUp || (_game == game && _applied)))
            {
                _saidExclusive = true;
                AppLog.Write("WRN", "App",
                    $"Окно-компаньон: игра (PID {gamePid}) выводится на экран монопольно" +
                    (resizable ? ", хотя её окно увеличено на пиксель" : " (не Ren'Py, размер её окна не трогаем)") +
                    " — закреплённое окно над ней может быть не видно. Поможет оконный режим игры.", null);
            }
        }
        catch
        {
            // окно уже закрыто
        }
    }

    /// <summary>
    /// Возвращает окну игры размер «ровно во весь экран». Вызывается, когда окно-компаньон
    /// закрыто, откреплено, свёрнуто или показывает другую игру.
    /// </summary>
    public void Release()
    {
        if (!OperatingSystem.IsWindows() || _game == IntPtr.Zero)
        {
            Forget();
            return;
        }
        try
        {
            // Размер ещё наш — или просьба увеличить в пути (тогда отмена встанет в очередь следом).
            if (IsWindow(_game) && GetWindowRect(_game, out var now)
                && (IsStretched(now, _screen) || (!_applied && now.Equals(_screen))))
            {
                SetWindowPos(_game, IntPtr.Zero, _screen.Left, _screen.Top,
                    _screen.Right - _screen.Left, _screen.Bottom - _screen.Top, ResizeFlags);
            }
        }
        catch
        {
            // окно уже закрыто
        }
        Forget();
    }

    private void Forget()
    {
        _game = IntPtr.Zero;
        _applied = false;
        _gaveUp = false;
        _ignored = 0;
        _undone.Clear();
        _raisedInRow = 0;
        _saidResized = _saidExclusive = _saidRaised = _saidStuck = false;
    }

    /// <summary>Окно игры ровно во весь экран делает на пиксель выше.</summary>
    private void KeepOffExclusive(IntPtr game)
    {
        if (!GetWindowRect(game, out var now)) return;
        var tick = Environment.TickCount64;

        if (_game == game)
        {
            if (IsStretched(now, _screen))
            {
                _applied = true; // всё на месте
                _ignored = 0;
                return;
            }
            if (!now.Equals(_screen))
            {
                // Игра сама сменила размер (вышла из полного экрана, сменился экран).
                _game = IntPtr.Zero;
                _applied = false;
            }
            else if (_applied)
            {
                // Игра вернула размер «ровно во весь экран». Раз-другой — бывает
                // (перешла в окно и обратно), постоянно — значит, она так хочет.
                _applied = false;
                _undone.Enqueue(tick);
                while (_undone.Count > 0 && tick - _undone.Peek() > 60_000) _undone.Dequeue();
                if (_undone.Count > MaxUndonePerMinute)
                {
                    GiveUp("игра каждый раз возвращает своему окну размер во весь экран");
                    return;
                }
            }
            else
            {
                // Просьба ещё в пути: игра занята или не отвечает.
                if (tick - _requestedAt < RequestPatienceMs || IsHungAppWindow(game)) return;
                if (++_ignored >= MaxIgnoredRequests)
                {
                    GiveUp("окно игры не принимает новый размер");
                    return;
                }
            }
        }

        if (!IsBorderless(game) || !TryGetScreen(game, out var screen)) return;
        if (IsStretched(now, screen))
        {
            // Уже увеличено — нами, до перезапуска лаунчера. Берём на учёт, чтобы потом вернуть.
            _game = game;
            _screen = screen;
            _applied = true;
            return;
        }
        if (!now.Equals(screen)) return;

        // Асинхронно: если игра сейчас не разбирает сообщения, наш поток её не ждёт.
        SetWindowPos(game, IntPtr.Zero, now.Left, now.Top,
            now.Right - now.Left, now.Bottom - now.Top + 1, ResizeFlags);
        if (_game != game) _ignored = 0;
        _game = game;
        _screen = now;
        _applied = false;
        _requestedAt = tick;
        if (!_saidResized)
        {
            _saidResized = true;
            AppLog.Info(
                $"Окно-компаньон: игра во весь экран ({now.Right - now.Left}x{now.Bottom - now.Top}) — её окно сделано " +
                "на пиксель выше, чтобы закреплённое окно было видно поверх (монопольный вывод был: " +
                $"{(ScreenIsExclusive() ? "да" : "нет")}).");
        }
    }

    private void GiveUp(string why)
    {
        _gaveUp = true;
        AppLog.Write("WRN", "App",
            $"Окно-компаньон: {why} — больше его не меняем. Закреплённое окно над игрой может быть не видно.", null);
    }

    /// <summary>
    /// Окно стоит как <paramref name="screen"/>, только ниже на пиксель-другой
    /// (второй — запас на округление, когда Windows сама масштабирует окно игры).
    /// </summary>
    private static bool IsStretched(Rect window, Rect screen) =>
        window.Left == screen.Left && window.Top == screen.Top && window.Right == screen.Right
        && window.Bottom > screen.Bottom && window.Bottom - screen.Bottom <= 2;

    /// <summary>Окно верхнего уровня без заголовка — так выглядит игра в полном экране.</summary>
    private static bool IsBorderless(IntPtr window)
    {
        var style = GetWindowLong(window, GwlStyle);
        return (style & WsChild) == 0 && (style & WsCaption) != WsCaption;
    }

    /// <summary>Границы монитора, на котором стоит окно.</summary>
    private static bool TryGetScreen(IntPtr window, out Rect screen)
    {
        screen = default;
        var monitor = MonitorFromWindow(window, MonitorDefaultToNull);
        if (monitor == IntPtr.Zero) return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;
        screen = info.Monitor;
        return true;
    }

    /// <summary>
    /// Самое большое видимое окно игры и признак «какое-то окно игры стоит выше нашего».
    /// </summary>
    private static (IntPtr Game, bool Above) FindGameWindow(IntPtr companion, int gamePid)
    {
        var best = IntPtr.Zero;
        long bestArea = 0;
        var above = false;
        var passedCompanion = false;

        // Перечисление идёт сверху вниз по порядку окон и по снимку списка,
        // так что не зациклится, даже если порядок меняется прямо сейчас.
        EnumWindowsProc callback = (hwnd, _) =>
        {
            if (hwnd == companion)
            {
                passedCompanion = true;
                return true;
            }
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != (uint)gamePid || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (!GetWindowRect(hwnd, out var rect)) return true;
            long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
            if (area <= 0) return true;
            if (!passedCompanion) above = true;
            if (area > bestArea)
            {
                bestArea = area;
                best = hwnd;
            }
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return (best, above);
    }

    private static bool IsTopmost(IntPtr window) => (GetWindowLong(window, GwlExStyle) & WsExTopmost) != 0;

    /// <summary>Экран сейчас занят монопольно (полноэкранный вывод мимо оконного менеджера).</summary>
    private static bool ScreenIsExclusive()
    {
        try { return D3DKMTCheckExclusiveOwnership(); }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct Rect(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int WsChild = 0x40000000;
    private const int WsCaption = 0x00C00000;
    private const int WsExTopmost = 0x00000008;
    private const uint MonitorDefaultToNull = 0;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint SwpAsyncWindowPos = 0x4000;
    private const uint ResizeFlags = SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder | SwpAsyncWindowPos;
    private static readonly IntPtr HwndTopmost = new(-1);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool D3DKMTCheckExclusiveOwnership();
}
