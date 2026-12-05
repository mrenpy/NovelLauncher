using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace NovelLauncher.Helpers;

/// <summary>
/// Steam-style скриншоты: глобальный low-level хук на клавишу скриншота
/// (WH_KEYBOARD_LL; по умолчанию F12, меняется в настройках — <see cref="HotKeys"/>).
/// Работает только пока жива хотя бы одна игра, запущенная через лаунчер.
/// Снимок — окно игры (или весь экран, если hwnd не найден) →
/// screenshots/&lt;название игры&gt;/yyyy-MM-dd_HH-mm-ss-fff.png
///
/// Хук ставится при запуске первой игры и снимается, когда закрыта последняя:
/// пока игр нет, нажатия клавиш во всей системе не проходят через лаунчер.
/// Пока игра идёт, хук работает и при свёрнутом в трей окне.
/// Ставится на UI-потоке — low-level хуку нужен поток с очередью сообщений.
/// </summary>
public static class ScreenshotService
{
    private const int WhKeyboardLl = 13;
    private const int WmKeydown = 0x0100;
    private const int WmSyskeydown = 0x0104;   // клавиша вместе с Alt и F10

    private static IntPtr _hookId = IntPtr.Zero;
    private static NativeMethods.HookProc? _hookProc; // держим делегат живым

    /// <summary>pid процесса игры -> (id, название для папки).</summary>
    private static readonly ConcurrentDictionary<int, (int GameId, string Title)> Tracked = new();

    private static DateTime _lastShot = DateTime.MinValue;

    /// <summary>Срабатывает после сохранения файла (pid, gameId, путь файла, прямоугольник окна игры).</summary>
    public static event Action<int, int, string, System.Drawing.Rectangle>? ShotSaved;

    /// <summary>Папка скриншотов конкретной игры (без создания).</summary>
    public static string DirFor(string gameTitle) =>
        Path.Combine(PathHelper.BaseDirectory, "screenshots", SanitizeFileName(gameTitle));

    /// <summary>Имя папки игры (sanitize недопустимых символов).</summary>
    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        return string.IsNullOrWhiteSpace(clean) ? "game" : clean;
    }

    /// <summary>Регистрирует процесс игры — пока он жив, клавиша скриншота пишет снимки.</summary>
    public static void Track(int processId, int gameId, string gameTitle)
    {
        Tracked[processId] = (gameId, gameTitle);
        RunOnUiThread(Init);
    }

    /// <summary>Процесс игры завершился. Последняя игра — снимаем хук.</summary>
    public static void Untrack(int processId)
    {
        Tracked.TryRemove(processId, out _);
        RunOnUiThread(() =>
        {
            if (Tracked.IsEmpty) Shutdown();
        });
    }

    private static void RunOnUiThread(Action action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            action();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(action);
    }

    /// <summary>Ставит глобальный хук. Идемпотентно.</summary>
    private static void Init()
    {
        if (!OperatingSystem.IsWindows() || _hookId != IntPtr.Zero) return;
        _hookProc = HookCallback;
        _hookId = NativeMethods.SetWindowsHookEx(WhKeyboardLl, _hookProc,
            NativeMethods.GetModuleHandle(null), 0);
    }

    public static void Shutdown()
    {
        if (_hookId == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hookId);
        _hookId = IntPtr.Zero;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WmKeydown || wParam == (IntPtr)WmSyskeydown)
            && !Tracked.IsEmpty
            && IsShotKey(Marshal.ReadInt32(lParam))
            && DateTime.Now - _lastShot > TimeSpan.FromMilliseconds(500))
        {
            _lastShot = DateTime.Now;
            _ = Task.Run(CaptureAsync);
        }
        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    /// <summary>
    /// Нажата ли именно клавиша скриншота: код совпал, а Ctrl / Alt / Shift зажаты
    /// ровно те, что в сочетании (F12 не срабатывает на Ctrl+F12 и наоборот).
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsShotKey(int vk)
    {
        var key = HotKeys.Screenshot;
        return vk == key.Vk
               && Down(0x11) == key.Ctrl && Down(0x12) == key.Alt && Down(0x10) == key.Shift;

        static bool Down(int modifier) => (NativeMethods.GetAsyncKeyState(modifier) & 0x8000) != 0;
    }

    /// <summary>
    /// Выбирает цель и пишет файл. Если активное окно — игра из трекинга,
    /// снимаем её; иначе — первую отслеживаемую.
    ///
    /// Если в игру заинжектен оверлей — кадр берётся из backbuffer'а в момент
    /// Present/SwapBuffers (команда SHOT): это ровно тот кадр, что на экране,
    /// и он работает в эксклюзивном fullscreen. Fallback — CopyFromScreen
    /// с задержкой 250 мс (экранный DC у D3D-игр отстаёт от свежего кадра).
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task CaptureAsync()
    {
        try
        {
            int pid;
            (int GameId, string Title) target;

            // Фореграунд-окно — наша игра? Снимаем именно её.
            var fg = NativeMethods.GetForegroundWindow();
            NativeMethods.GetWindowThreadProcessId(fg, out var fgPid);
            if (Tracked.TryGetValue((int)fgPid, out var fgEntry))
            {
                pid = (int)fgPid;
                target = fgEntry;
            }
            else
            {
                var first = Tracked.First();
                pid = first.Key;
                target = first.Value;
            }

            // Прямоугольник окна игры — для фолбэка и размеров тоста.
            var rect = ResolveGameRect(pid);
            if (rect.Width <= 0 || rect.Height <= 0) return;

            var dir = DirFor(target.Title);
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir,
                $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss-fff}.png");

            // 1) Захват внутри игры — самый точный путь.
            var reply = await Task.Run(
                () => OverlayService.Shot(pid, file)).ConfigureAwait(false);
            if (reply == "OK" && File.Exists(file))
            {
                PlayShutterSound();
                ShotSaved?.Invoke(pid, target.GameId, file, rect);
                return;
            }

            // 2) Фолбэк: экранный DC + пауза, чтобы DWM догнал свежий кадр.
            await Task.Delay(250).ConfigureAwait(false);
            using (var bmp = new System.Drawing.Bitmap(rect.Width, rect.Height))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                    g.CopyFromScreen(rect.X, rect.Y, 0, 0, bmp.Size);
                bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            }

            PlayShutterSound();
            ShotSaved?.Invoke(pid, target.GameId, file, rect);
        }
        catch
        {
            // Скриншот — best-effort: не роняем лаунчер из-за хука.
        }
    }

    // ---- Звук затвора: подтверждение снимка и в эксклюзивном полном экране,
    //      где topmost-тост не отрисуется (без инъекции — как у Steam). ----

    private static readonly byte[] ShutterWav = BuildShutterWav();
    private static readonly GCHandle ShutterPin =
        GCHandle.Alloc(ShutterWav, GCHandleType.Pinned);
    private const uint SndMemory = 0x0004;
    private const uint SndAsync = 0x0001;
    private const uint SndNoStop = 0x0010;

    /// <summary>Короткий «щелчок затвора» из пинned-WAV; ошибки глушим.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void PlayShutterSound()
    {
        try
        {
            NativeMethods.PlaySound(ShutterPin.AddrOfPinnedObject(),
                IntPtr.Zero, SndMemory | SndAsync | SndNoStop);
        }
        catch { /* звук — best-effort */ }
    }

    /// <summary>
    /// Синтезирует WAV в памяти: два шумовых щелчка (~35 мс и ~45 мс,
    /// экспоненциальное затухание) — похоже на затвор камеры. 44.1 кГц, 16 бит, моно.
    /// </summary>
    private static byte[] BuildShutterWav()
    {
        const int rate = 44100;
        var rnd = new Random(12345);

        // (длительность, громкость, сдвиг частоты — второй щелчок ниже/тише)
        var clicks = new[] { (ms: 35, amp: 0.9, decay: 55.0), (ms: 45, amp: 0.55, decay: 45.0) };
        using var pcm = new MemoryStream();
        void WriteClick(int ms, double amp, double decay)
        {
            var n = rate * ms / 1000;
            for (var i = 0; i < n; i++)
            {
                var t = (double)i / n;
                var env = Math.Exp(-t * decay / 10.0);
                var v = (short)((rnd.NextDouble() * 2 - 1) * amp * env * short.MaxValue);
                pcm.Write(BitConverter.GetBytes(v));
            }
        }
        void WriteSilence(int ms)
        {
            var n = rate * ms / 1000;
            var zeros = new byte[n * 2]; // 16-битные сэмплы — по 2 байта
            pcm.Write(zeros);
        }

        WriteClick(clicks[0].ms, clicks[0].amp, clicks[0].decay);
        WriteSilence(25);
        WriteClick(clicks[1].ms, clicks[1].amp, clicks[1].decay);

        var data = pcm.ToArray();
        using var wav = new MemoryStream();
        void W(byte[] b) => wav.Write(b);
        void W32(int v) => wav.Write(BitConverter.GetBytes(v));
        void W16(short v) => wav.Write(BitConverter.GetBytes(v));

        W("RIFF"u8.ToArray()); W32(36 + data.Length); W("WAVE"u8.ToArray());
        W("fmt "u8.ToArray()); W32(16); W16(1); W16(1); W32(rate);
        W32(rate * 2); W16(2); W16(16);
        W("data"u8.ToArray()); W32(data.Length); W(data);
        return wav.ToArray();
    }

    /// <summary>Прямоугольник главного окна процесса или экран целиком.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static System.Drawing.Rectangle ResolveGameRect(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var hwnd = process.MainWindowHandle;
            if (hwnd != IntPtr.Zero
                && NativeMethods.GetWindowRect(hwnd, out var r)
                && r.Right - r.Left > 0 && r.Bottom - r.Top > 0)
            {
                return new System.Drawing.Rectangle(
                    r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            }
        }
        catch { /* процесс мог завершиться */ }

        var w = NativeMethods.GetSystemMetrics(0); // SM_CXSCREEN
        var h = NativeMethods.GetSystemMetrics(1); // SM_CYSCREEN
        return new System.Drawing.Rectangle(0, 0, w > 0 ? w : 1920, h > 0 ? h : 1080);
    }

    private static class NativeMethods
    {
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn,
            IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode,
            IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("winmm.dll", SetLastError = true)]
        public static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }
    }
}
