#if DEBUG
using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace NovelLauncher.Helpers;

/// <summary>
/// Только для отладочной сборки: имитация зависаний для проверки HangWatchdog.
///   NL_TEST_HANG=ui-block@25        через 25 с после открытия окна UI-поток засыпает навсегда
///   NL_TEST_HANG=ui-block@25:15     … на 15 с (ложная тревога: перезапуска быть не должно)
///   NL_TEST_HANG=ui-spin@25         UI-поток крутится в цикле
///   NL_TEST_HANG=render-errors@25   10 «ошибок отрисовки» в секунду (путь RenderWatchdog)
///   NL_TEST_HANG=render-spin@25     настоящий поток отрисовки Avalonia уходит в бесконечный цикл,
///                                   интерфейс при этом жив (как застрявший после сна видеодрайвер)
///   NL_TEST_HANG=render-spin@25:30  … на 30 с (ложная тревога: перезапуска быть не должно)
///   NL_TEST_HANG_MAXGEN=N           зависать, только пока перезапусков подряд меньше N (по умолчанию 1)
/// Переменные наследуются перезапущенным экземпляром — так проверяется цепочка перезапусков.
/// </summary>
internal static class DebugHangHooks
{
    /// <summary>
    /// NL_TEST_STARTUP_BLOCK_GEN=N — экземпляр с N перезапусками подряд виснет прямо при
    /// запуске (до подключения диспетчера к сторожу), как при сломанном после сна драйвере.
    /// </summary>
    public static void StartupBlock()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("NL_TEST_STARTUP_BLOCK_GEN"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var gen)
            && StartupOptions.Current.RecoveryCount == gen)
        {
            AppLog.Info($"[TEST] имитация: зависание при запуске (поколение {gen})");
            Thread.Sleep(Timeout.Infinite);
        }
    }

    public static void Install(Window window)
    {
        var spec = Environment.GetEnvironmentVariable("NL_TEST_HANG");
        if (string.IsNullOrWhiteSpace(spec)) return;

        var maxGen = int.TryParse(Environment.GetEnvironmentVariable("NL_TEST_HANG_MAXGEN"),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) ? g : 1;
        if (StartupOptions.Current.RecoveryCount >= maxGen) return;

        var at = spec.IndexOf('@');
        var mode = at < 0 ? spec : spec[..at];
        var timing = at < 0 ? "20" : spec[(at + 1)..];
        var colon = timing.IndexOf(':');
        var delay = double.Parse(colon < 0 ? timing : timing[..colon], CultureInfo.InvariantCulture);
        var duration = colon < 0 ? -1 : double.Parse(timing[(colon + 1)..], CultureInfo.InvariantCulture);

        window.Opened += (_, _) =>
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(delay) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                AppLog.Info($"[TEST] имитация: {spec}");
                switch (mode)
                {
                    case "ui-block":
                        Thread.Sleep(duration < 0 ? Timeout.Infinite : (int)(duration * 1000));
                        break;
                    case "ui-spin":
                        var sw = Stopwatch.StartNew();
                        while (duration < 0 || sw.Elapsed.TotalSeconds < duration) { Thread.SpinWait(1000); }
                        break;
                    case "render-errors":
                        new Thread(() =>
                        {
                            while (true)
                            {
                                RenderWatchdog.ReportRenderLoopException(new InvalidOperationException("test render error"));
                                Thread.Sleep(100);
                            }
                        }) { IsBackground = true, Name = "TestRenderErrors" }.Start();
                        break;
                    case "render-spin":
                        // Свой визуал рисуется на потоке отрисовки («DwmRenderTimerLoop»):
                        // его OnRender и крутит этот поток, держа замок композитора.
                        if (ElementComposition.GetElementVisual(window)?.Compositor is { } compositor)
                        {
                            var visual = compositor.CreateCustomVisual(new SpinHandler(duration));
                            visual.Size = new Avalonia.Vector(8, 8);
                            ElementComposition.SetElementChildVisual(window, visual);
                        }
                        break;
                }
            };
            timer.Start();
        };
    }

    private sealed class SpinHandler : CompositionCustomVisualHandler
    {
        private readonly double _seconds;
        private bool _done;

        public SpinHandler(double seconds) => _seconds = seconds;

        public override void OnRender(ImmediateDrawingContext drawingContext)
        {
            if (_done) return;
            _done = true;
            var sw = Stopwatch.StartNew();
            while (_seconds < 0 || sw.Elapsed.TotalSeconds < _seconds) Thread.SpinWait(1000);
        }
    }
}
#endif
