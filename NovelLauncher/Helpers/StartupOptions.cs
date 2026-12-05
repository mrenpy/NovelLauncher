using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using NovelLauncher.Models;

namespace NovelLauncher.Helpers;

/// <summary>Состояние окна, в котором его нужно показать после перезапуска.</summary>
public enum StartWindowState { Default, Hidden, Minimized, Normal, Maximized }

/// <summary>
/// Запущенная игра, отслеживание которой подхватывает новый экземпляр.
/// CheckpointUtc — когда прежний экземпляр записал её время: с этого момента и считаем дальше.
/// </summary>
public readonly record struct AttachedGame(int ProcessId, int GameId, DateTime? CheckpointUtc = null);

/// <summary>Положение и размер окна в обычном (не развёрнутом) состоянии.</summary>
public readonly record struct WindowBounds(int X, int Y, double Width, double Height);

/// <summary>
/// Параметры запуска. Обычный запуск — без аргументов. Аргументы передаёт
/// сам лаунчер, когда перезапускается после сбоя отрисовки (см. RenderRecovery):
///   --recovered-from=PID   дождаться выхода прежнего экземпляра
///   --recovered-at=TICKS   когда случился этот перезапуск (UTC)
///   --render=gpu|software  способ отрисовки на эту сессию
///   --window=hidden|minimized|normal|maximized
///   --restore=normal|maximized  каким окно вернуть из свёрнутого/трея
///   --bounds=X,Y,W,H       положение и размер обычного окна
///   --attach=PID:GAMEID[:TICKS]  продолжить учёт времени запущенной игры (можно несколько)
///   --recovery-count=N     какой это перезапуск подряд (защита от петли, см. HangWatchdog)
///   --recovery-reason=…    почему перезапустились: ui-hang, render-errors, render-spin, startup, rescue
/// Отдельно — --probe-thread=PID:TID:файл: не запуск лаунчера, а короткий замер потока
/// другого экземпляра (см. ThreadProbe); разбирается в Program.Main раньше всего остального.
/// </summary>
public sealed class StartupOptions
{
    public static StartupOptions Current { get; private set; } = new();

    public int? RecoveredFromPid { get; private init; }
    public DateTime? RecoveredAtUtc { get; private init; }
    public int RecoveryCount { get; private init; }
    public string? RecoveryReason { get; private init; }
    public bool? SoftwareRenderingOverride { get; private init; }
    public StartWindowState Window { get; private init; }
    public StartWindowState RestoreTo { get; private init; } = StartWindowState.Maximized;
    public WindowBounds? NormalBounds { get; private init; }
    public IReadOnlyList<AttachedGame> AttachedGames { get; private init; } = Array.Empty<AttachedGame>();

    /// <summary>Итоговый способ отрисовки этой сессии (выставляется в Program.Main).</summary>
    public bool SoftwareRendering { get; set; }

    public static StartupOptions Parse(string[] args)
    {
        int? from = null;
        DateTime? at = null;
        bool? software = null;
        var window = StartWindowState.Default;
        var restore = StartWindowState.Maximized;
        WindowBounds? bounds = null;
        var attached = new List<AttachedGame>();
        var recoveryCount = 0;
        string? recoveryReason = null;

        foreach (var arg in args)
        {
            var eq = arg.IndexOf('=');
            if (!arg.StartsWith("--", StringComparison.Ordinal) || eq < 0) continue;
            var name = arg[2..eq];
            var value = arg[(eq + 1)..];
            switch (name)
            {
                case "recovered-from" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid):
                    from = pid;
                    break;
                case "recovered-at" when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks):
                    at = new DateTime(ticks, DateTimeKind.Utc);
                    break;
                case "recovery-count" when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count):
                    recoveryCount = Math.Max(0, count);
                    break;
                case "recovery-reason":
                    recoveryReason = value;
                    break;
                case "render":
                    software = value.Equals("software", StringComparison.OrdinalIgnoreCase);
                    break;
                case "window":
                    Enum.TryParse(value, ignoreCase: true, out window);
                    break;
                case "restore":
                    if (Enum.TryParse<StartWindowState>(value, ignoreCase: true, out var r)
                        && r is StartWindowState.Normal or StartWindowState.Maximized)
                        restore = r;
                    break;
                case "bounds":
                    var b = value.Split(',');
                    if (b.Length == 4
                        && int.TryParse(b[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)
                        && int.TryParse(b[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)
                        && double.TryParse(b[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
                        && double.TryParse(b[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
                        && w > 0 && h > 0)
                        bounds = new WindowBounds(x, y, w, h);
                    break;
                case "attach":
                    var parts = value.Split(':');
                    if (parts.Length is 2 or 3
                        && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gpid)
                        && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gid))
                    {
                        DateTime? checkpoint = parts.Length == 3
                            && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)
                            ? new DateTime(t, DateTimeKind.Utc)
                            : null;
                        attached.Add(new AttachedGame(gpid, gid, checkpoint));
                    }
                    break;
            }
        }

        Current = new StartupOptions
        {
            RecoveredFromPid = from,
            RecoveredAtUtc = at,
            RecoveryCount = recoveryCount,
            RecoveryReason = recoveryReason,
            SoftwareRenderingOverride = software,
            Window = window,
            RestoreTo = restore,
            NormalBounds = bounds,
            AttachedGames = attached,
        };
        return Current;
    }

    /// <summary>
    /// Пользователь запустил лаунчер, а прежний экземпляр завис и был закрыт
    /// (reason = "rescue", Program.RescueHungInstance) или умер нештатно и оставил
    /// идущие игры в logs\sessions.txt (reason = "orphan"): работаем как перезапуск
    /// после сбоя — с его играми, но окно открываем как при обычном запуске.
    /// </summary>
    public static StartupOptions ForRescue(int previousPid, IReadOnlyList<AttachedGame> games, string reason)
    {
        Current = new StartupOptions
        {
            RecoveredFromPid = previousPid,
            RecoveredAtUtc = DateTime.UtcNow,
            RecoveryCount = 0,
            RecoveryReason = reason,
            Window = StartWindowState.Default,
            AttachedGames = games,
        };
        return Current;
    }

    /// <summary>Аргументы для аварийного перезапуска (см. HangWatchdog).</summary>
    public static IEnumerable<string> RecoveryArgs(int currentPid, bool software, StartWindowState window,
        StartWindowState restoreTo, WindowBounds? normalBounds, IEnumerable<AttachedGame> games,
        int recoveryCount, string reason)
    {
        yield return FormattableString.Invariant($"--recovery-count={recoveryCount}");
        yield return "--recovery-reason=" + reason;
        yield return FormattableString.Invariant($"--recovered-from={currentPid}");
        yield return FormattableString.Invariant($"--recovered-at={DateTime.UtcNow.Ticks}");
        yield return software ? "--render=software" : "--render=gpu";
        yield return "--window=" + window.ToString().ToLowerInvariant();
        yield return "--restore=" + restoreTo.ToString().ToLowerInvariant();
        if (normalBounds is { } nb)
            yield return FormattableString.Invariant($"--bounds={nb.X},{nb.Y},{nb.Width:0.##},{nb.Height:0.##}");
        foreach (var g in games)
            yield return g.CheckpointUtc is { } t
                ? FormattableString.Invariant($"--attach={g.ProcessId}:{g.GameId}:{t.Ticks}")
                : FormattableString.Invariant($"--attach={g.ProcessId}:{g.GameId}");
    }

    /// <summary>
    /// Настройка «отрисовка процессором» из БД — читается до старта Avalonia,
    /// напрямую через SQLite (без EF): одна строка из AppSettings.
    /// Нет базы/таблицы/записи — значит видеокарта (по умолчанию).
    /// </summary>
    public static bool ReadSoftwareRenderingSetting()
    {
        try
        {
            if (!File.Exists(PathHelper.DatabasePath)) return false;
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = PathHelper.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                // Читает и сторож зависаний в аварии — долго ждать занятую базу нельзя.
                DefaultTimeout = 1,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM AppSettings WHERE Key = $key";
            command.Parameters.AddWithValue("$key", SettingKeys.RenderMode);
            return command.ExecuteScalar() is string value
                   && value.Equals(SettingKeys.RenderModeSoftware, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
