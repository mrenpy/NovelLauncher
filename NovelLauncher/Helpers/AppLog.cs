using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Avalonia.Logging;

namespace NovelLauncher.Helpers;

/// <summary>
/// Лог в файл logs\launcher.log рядом с exe (портативно).
///
/// Раньше предупреждения Avalonia уходили в Trace — на ноутбуке их никто не видел,
/// и понять, почему лаунчер грузит процессор, было нечем. Теперь они здесь.
/// Защита от лавины: одинаковое сообщение пишется не чаще раза в минуту
/// (с числом пропущенных), полный стек исключения — не чаще раза в час,
/// файл больше 2 МБ уезжает в launcher.1.log. Потокобезопасен.
/// </summary>
public static class AppLog
{
    private const long MaxFileBytes = 2 * 1024 * 1024;
    private const long RepeatIntervalMs = 60_000;
    private const long StackIntervalMs = 60 * 60_000;

    private static readonly object Lock = new();

    /// <summary>Ключ сообщения -> когда писали (монотонные мс), сколько пропущено, когда писали стек.</summary>
    private static readonly Dictionary<string, (long LastWritten, int Suppressed, long LastStack)> Seen = new();

    private static string Dir => Path.Combine(PathHelper.BaseDirectory, "logs");

    public static string FilePath => Path.Combine(Dir, "launcher.log");

    public static void Info(string message) => Write("INF", "App", message, null);

    public static void Warn(string message, Exception? error = null) => Write("WRN", "App", message, error);

    /// <summary>Запись с защитой от повторов. key — что считать «тем же сообщением».</summary>
    internal static void Write(string level, string area, string message, Exception? error, string? key = null)
    {
        try
        {
            // Интервалы — по монотонным часам (перевод времени их не ломает),
            // в файл — обычное местное время.
            var tick = Environment.TickCount64;
            key ??= area + "|" + message;
            string? suffix = null;
            bool withStack;

            // Не ждём лок дольше 2 с: лог пишет и сторож зависаний, ему нельзя
            // застрять из-за того, что другой поток повис на записи в файл.
            var taken = false;
            Monitor.TryEnter(Lock, 2000, ref taken);
            if (!taken) return;
            try
            {
                if (Seen.Count > 500) Seen.Clear(); // неделями копить ключи незачем

                if (Seen.TryGetValue(key, out var state))
                {
                    if (tick - state.LastWritten < RepeatIntervalMs)
                    {
                        Seen[key] = state with { Suppressed = state.Suppressed + 1 };
                        return;
                    }
                    if (state.Suppressed > 0)
                        suffix = $" (ещё {state.Suppressed} раз с прошлой записи)";
                    withStack = error is not null && tick - state.LastStack >= StackIntervalMs;
                    Seen[key] = (tick, 0, withStack ? tick : state.LastStack);
                }
                else
                {
                    withStack = error is not null;
                    Seen[key] = (tick, 0, withStack ? tick : long.MinValue / 2);
                }

                var line = new StringBuilder()
                    .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                    .Append(' ').Append(level).Append(" [").Append(area).Append("] ")
                    .Append(message).Append(suffix);
                if (error is not null)
                    line.AppendLine().Append("    ").Append(withStack ? error.ToString() : Describe(error));
                line.AppendLine();

                Directory.CreateDirectory(Dir);
                RotateIfLarge();
                File.AppendAllText(FilePath, line.ToString(), Encoding.UTF8);
            }
            finally
            {
                Monitor.Exit(Lock);
            }

#if DEBUG
            System.Diagnostics.Trace.WriteLine($"[{area}] {message}");
#endif
        }
        catch
        {
            // Лог не должен ронять приложение: диск полон, нет прав — молча пропускаем.
        }
    }

    /// <summary>Тип и сообщение исключения со всей цепочкой внутренних.</summary>
    internal static string Describe(Exception error)
    {
        var sb = new StringBuilder();
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (sb.Length > 0) sb.Append(" ---> ");
            sb.Append(e.GetType().FullName).Append(": ").Append(e.Message);
        }
        return sb.ToString();
    }

    private static void RotateIfLarge()
    {
        try
        {
            var file = new FileInfo(FilePath);
            if (!file.Exists || file.Length <= MaxFileBytes) return;
            var old = Path.Combine(Dir, "launcher.1.log");
            File.Delete(old);
            File.Move(FilePath, old);
        }
        catch
        {
            // Не вышло повернуть (файл занят) — пишем дальше в текущий, повернём в следующий раз.
        }
    }
}

/// <summary>
/// Приёмник логов Avalonia (Logger.Sink): Warning и выше — в AppLog.
/// Заодно сообщает сторожу отрисовки о каждом «Exception in render loop»
/// и замечает, если видеокарта не запустилась и Avalonia тихо ушла на процессор.
/// </summary>
public sealed class AvaloniaFileLogSink : ILogSink
{
    private const string RenderLoopException = "Exception in render loop";

    /// <summary>
    /// Warning и выше. Кроме предупреждений привязок: при каждой смене выбора
    /// их пачка («SelectedGame: Value is null») — безвредный шум, для диагностики бесполезный.
    /// </summary>
    public bool IsEnabled(LogEventLevel level, string area) =>
        level >= LogEventLevel.Warning && !(level == LogEventLevel.Warning && area == LogArea.Binding);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        => Log(level, area, source, messageTemplate, Array.Empty<object?>());

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate,
        params object?[] propertyValues)
    {
        if (!IsEnabled(level, area)) return;

        Exception? error = null;
        foreach (var value in propertyValues)
            if (value is Exception ex) { error = ex; break; }

        if (messageTemplate.StartsWith(RenderLoopException, StringComparison.Ordinal))
            RenderWatchdog.ReportRenderLoopException(error);

        // ANGLE (Direct3D) не поднялся — Avalonia молча рисует процессором.
        if (area == "OpenGL"
            && (messageTemplate.StartsWith("Unable to initialize ANGLE", StringComparison.Ordinal)
                || messageTemplate.StartsWith("Unable to load ANGLE", StringComparison.Ordinal))
            && !StartupOptions.Current.SoftwareRendering)
        {
            StartupOptions.Current.SoftwareRendering = true;
            AppLog.Info("Видеокарта недоступна — фактически отрисовка идёт через процессор.");
        }

        var message = Format(messageTemplate, propertyValues);
        if (source is not null)
            message = source.GetType().Name + ": " + message;

        // Ключ — готовый текст: разные ошибки (и разные исключения) не сливаются в одну строку,
        // а одна и та же, повторяющаяся десятки раз в секунду, пишется раз в минуту.
        AppLog.Write(LevelName(level), area, message, error, key: area + "|" + message);
    }

    private static string LevelName(LogEventLevel level) => level switch
    {
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Error => "ERR",
        LogEventLevel.Fatal => "FTL",
        _ => level.ToString().ToUpperInvariant(),
    };

    /// <summary>"Exception in render loop: {Error}" + [ex] -> текст; исключения — тип и сообщение.</summary>
    private static string Format(string template, object?[] values)
    {
        if (values.Length == 0) return template;
        var sb = new StringBuilder();
        var index = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            var close = c == '{' ? template.IndexOf('}', i + 1) : -1;
            if (close < 0)
            {
                sb.Append(c);
                continue;
            }
            var value = index < values.Length ? values[index++] : null;
            sb.Append(value switch
            {
                Exception ex => AppLog.Describe(ex),
                null => "null",
                _ => Convert.ToString(value, CultureInfo.InvariantCulture),
            });
            i = close;
        }
        return sb.ToString();
    }
}
