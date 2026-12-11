using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelLauncher.Helpers;

namespace NovelLauncher.ViewModels;

/// <summary>Связь окна-компаньона с запущенной игрой.</summary>
public enum CompanionLink
{
    NotRunning,
    NoOverlay,
    NotRenPy,
    Starting,
    Busy,
    OldAgent,
    Failed,
    Ready
}

/// <summary>
/// Окно-компаньон игры: заметки, прохождение, подсказки к выборам и переменные.
/// Заметки и прохождения работают для любой игры и без её запуска; «Выборы»
/// и «Переменные» спрашивают агента nl_agent.py в запущенной игре на Ren'Py.
/// Игру опрашиваем раз в секунду и только пока открыта вкладка, которой это нужно.
/// </summary>
public partial class CompanionViewModel : ViewModelBase
{
    public const string TabNotes = "Notes";
    public const string TabGuide = "Guide";
    public const string TabChoices = "Choices";
    public const string TabVars = "Vars";

    private readonly Func<int?> _pidOf;
    private readonly bool _renPyEngine;
    private readonly CompanionState _state;
    private readonly DispatcherTimer _poll;
    private bool _pollBusy;
    private bool _closed;
    private int _tick;

    /// <summary>Процесс, про который уже известно «не Ren'Py»: его больше не спрашиваем.</summary>
    private int _notRenPyPid;

    public int GameId { get; }
    public string GameTitle { get; }

    /// <summary>PID запущенной игры или null. Только из UI-потока.</summary>
    public int? GamePid => _closed ? null : _pidOf();

    /// <summary>Игра на Ren'Py: так записано в её карточке либо в ней уже ответил наш агент.</summary>
    public bool IsRenPyGame => _renPyEngine || Link is CompanionLink.Ready or CompanionLink.OldAgent;

    // ---- то, что умеет только окно (ставится из CompanionWindow)

    /// <summary>Выбор файлов прохождения.</summary>
    public Func<Task<System.Collections.Generic.IReadOnlyList<string>>>? PickGuideFilesAsync { get; set; }

    /// <summary>Текст из буфера обмена.</summary>
    public Func<Task<string?>>? ReadClipboardAsync { get; set; }

    /// <summary>Вопрос с подтверждением: заголовок, текст, подпись кнопки.</summary>
    public Func<string, string, string, Task<bool>>? ConfirmAsync { get; set; }

    /// <summary>Прокрутить прохождение к абзацу с этим номером.</summary>
    public Action<int>? ScrollGuideTo { get; set; }

    /// <summary>В заметки дописан текст: поставить курсор в конец.</summary>
    public Action? NotesAppended { get; set; }

    /// <param name="pidOf">PID запущенной игры или null. Вызывается из UI-потока.</param>
    /// <param name="renPyEngine">В карточке игры указан движок Ren'Py.</param>
    public CompanionViewModel(int gameId, string gameTitle, Func<int?> pidOf, bool renPyEngine)
    {
        GameId = gameId;
        GameTitle = gameTitle;
        _pidOf = pidOf;
        _renPyEngine = renPyEngine;
        _state = CompanionStore.LoadState(gameId);
        _tab = _state.Tab is TabGuide or TabChoices or TabVars ? _state.Tab : TabNotes;
        _followChoice = _state.FollowChoice;
        _spoilers = _state.Spoilers;

        // В окне строки заметок разделяет LF, в файле — CRLF.
        _notesText = CompanionStore.ReadNotes(gameId).Replace("\r\n", "\n").Replace('\r', '\n');
        _notesSaved = _notesText;
        _notesTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _notesTimer.Tick += (_, _) => FlushNotes();

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            ApplySearch();
        };

        _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _poll.Tick += (_, _) => _ = PollAsync();

        foreach (var favorite in _state.Favorites)
            Favorites.Add(new VarRow(favorite.Path, favorite.Key) { IsFavorite = true });

        ReloadGuides(_state.Guide);
    }

    /// <summary>Окно показано и готово принимать команды модели.</summary>
    public void Start()
    {
        UpdatePolling();
        if (Tab == TabVars) _ = OpenVarsAsync();
    }

    /// <summary>Окно закрывается: дописать заметки, запомнить состояние, остановить опрос.</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _poll.Stop();
        _searchTimer.Stop();
        CancelGuideLoad();
        FlushNotes();
        CompanionStore.SaveState(GameId, _state);
        var oldImage = GuideImage;
        GuideImage = null;
        ImageDecoder.DisposeLater(oldImage);
    }

    // ---- вкладки

    [ObservableProperty]
    private string _tab;

    public bool IsNotesTab { get => Tab == TabNotes; set { if (value) Tab = TabNotes; } }
    public bool IsGuideTab { get => Tab == TabGuide; set { if (value) Tab = TabGuide; } }
    public bool IsChoicesTab { get => Tab == TabChoices; set { if (value) Tab = TabChoices; } }
    public bool IsVarsTab { get => Tab == TabVars; set { if (value) Tab = TabVars; } }

    /// <summary>Вкладка, которой нужна живая игра.</summary>
    public bool IsLiveTab => Tab is TabChoices or TabVars;

    partial void OnTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsNotesTab));
        OnPropertyChanged(nameof(IsGuideTab));
        OnPropertyChanged(nameof(IsChoicesTab));
        OnPropertyChanged(nameof(IsVarsTab));
        OnPropertyChanged(nameof(IsLiveTab));
        OnPropertyChanged(nameof(ShowLinkBanner));
        _state.Tab = value;
        FlushNotes();
        UpdatePolling();
        if (value == TabVars) _ = OpenVarsAsync();
    }

    // ---- связь с игрой

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkMessage), nameof(IsLinkReady), nameof(ShowLinkBanner))]
    private CompanionLink _link = CompanionLink.NotRunning;

    /// <summary>Игра стоит в главном меню: выборов нет, переменные — по умолчанию.</summary>
    [ObservableProperty]
    private bool _inMainMenu;

    public bool IsLinkReady => Link == CompanionLink.Ready;

    /// <summary>Полоса «игра не на связи» — только на вкладках, которым игра нужна.</summary>
    public bool ShowLinkBanner => IsLiveTab && !IsLinkReady;

    public string LinkMessage => Link switch
    {
        CompanionLink.NotRunning => "Игра не запущена. Запустите её из лаунчера — и здесь появятся подсказки.",
        CompanionLink.NoOverlay => "Пока нет связи с игрой. Если она только что запустилась, подождите несколько секунд.",
        CompanionLink.NotRenPy => "Эта игра сделана не на Ren'Py: подсказки к выборам и переменные для неё недоступны. Заметки и прохождение работают.",
        CompanionLink.Starting => "Игра загружается…",
        CompanionLink.Busy => "Игра не отвечает: загрузка или пауза. Жду…",
        CompanionLink.OldAgent => "Игра запущена со старой версией меню лаунчера. Перезапустите игру.",
        CompanionLink.Failed => "Не удалось получить ответ от игры.",
        _ => string.Empty
    };

    private bool NeedsPolling =>
        !_closed && (IsLiveTab || (Tab == TabGuide && FollowChoice && Paragraphs.Count > 0));

    private void UpdatePolling()
    {
        if (NeedsPolling)
        {
            if (_poll.IsEnabled) return;
            _poll.Start();
            _ = PollAsync(); // первый ответ — сразу, а не через секунду
        }
        else
        {
            _poll.Stop();
        }
    }

    private static Task<(int Code, string Text)> AskAsync(int pid, string command) =>
        Task.Run(() => OverlayService.Agent(pid, command));

    /// <summary>PID игры, если с ней есть связь.</summary>
    private int? ReadyPid() => IsLinkReady ? _pidOf() : null;

    private async Task PollAsync()
    {
        if (_pollBusy || _closed) return;
        _pollBusy = true;
        try
        {
            _tick++;
            var pid = _pidOf();
            if (pid is null)
            {
                _notRenPyPid = 0;
                Link = CompanionLink.NotRunning;
                ResetLive();
                return;
            }
            if (pid == _notRenPyPid) return;
            // Игра не отвечает (загрузка, пауза): каждый вопрос ждёт ответа несколько
            // секунд и занимает канал оверлея — спрашиваем реже, чтобы не мешать скриншотам.
            if (Link == CompanionLink.Busy && _tick % 3 != 0) return;

            var (code, text) = await AskAsync(pid.Value, "info");
            if (_closed) return;
            if (code < 0)
            {
                Link = code switch
                {
                    -100 => CompanionLink.NoOverlay,
                    -4 or -1 => CompanionLink.NotRenPy,
                    -3 => CompanionLink.Starting,
                    -5 => CompanionLink.Busy,
                    _ => CompanionLink.Failed
                };
                if (code is -4 or -1) _notRenPyPid = pid.Value;
                if (code != -5) ResetLive();
                return;
            }

            int version;
            bool mainMenu;
            string menu;
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                version = root.TryGetProperty("v", out var v) && v.TryGetInt32(out var n) ? n : 0;
                mainMenu = root.TryGetProperty("main_menu", out var mm) && mm.ValueKind == JsonValueKind.True;
                menu = root.TryGetProperty("menu", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            }
            catch (JsonException)
            {
                Link = CompanionLink.Failed;
                return;
            }

            if (version < 2)
            {
                Link = CompanionLink.OldAgent;
                ResetLive();
                return;
            }

            Link = CompanionLink.Ready;
            InMainMenu = mainMenu;

            if (Tab == TabChoices)
                await RefreshChoicesAsync(pid.Value, menu);
            else if (Tab == TabGuide)
                await FollowMenuAsync(pid.Value, menu);
            else if (Tab == TabVars && _tick % 2 == 0)
                await RefreshFavoritesAsync(pid.Value);
        }
        catch (Exception ex)
        {
            AppLog.Write("WRN", "Companion", "Сбой опроса игры", ex);
        }
        finally
        {
            _pollBusy = false;
        }
    }

    /// <summary>Связи с игрой нет: всё, что показывало её состояние, очищается.</summary>
    private void ResetLive()
    {
        InMainMenu = false;
        ClearChoices();
        _followMenu = string.Empty;
        FollowInfo = string.Empty;
    }

    // ---- окно

    /// <summary>Вернуть фокус игре (Esc в окне-компаньоне).</summary>
    [RelayCommand]
    private void ReturnToGame()
    {
        if (_pidOf() is { } pid) GameWindow.Activate(pid);
    }

    /// <summary>Папка с заметками и прохождениями этой игры в Проводнике.</summary>
    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            var dir = CompanionStore.DirFor(GameId);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            AppLog.Write("WRN", "Companion", "Не удалось открыть папку заметок", ex);
        }
    }

    // ---- заметки

    private readonly DispatcherTimer _notesTimer;
    private string _notesSaved;

    [ObservableProperty]
    private string _notesText;

    [ObservableProperty]
    private string _notesStatus = string.Empty;

    partial void OnNotesTextChanged(string value)
    {
        if (_closed) return;
        NotesStatus = "Сохраняю…";
        _notesTimer.Stop();
        _notesTimer.Start();
    }

    /// <summary>Записывает заметки на диск, если они менялись.</summary>
    public void FlushNotes()
    {
        _notesTimer.Stop();
        var text = NotesText ?? string.Empty;
        if (text == _notesSaved) return;
        var onDisk = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
        if (CompanionStore.WriteNotes(GameId, onDisk))
        {
            _notesSaved = text;
            NotesStatus = "Сохранено";
        }
        else
        {
            NotesStatus = "Не удалось сохранить заметки";
        }
    }

    /// <summary>
    /// Быстрая заметка: дата, время и реплика, которая сейчас на экране игры.
    /// Без игры (или не на Ren'Py) — просто отметка времени.
    /// </summary>
    [RelayCommand]
    private async Task QuickNote()
    {
        var line = string.Empty;
        if (_pidOf() is { } pid)
        {
            var (code, text) = await AskAsync(pid, "line");
            if (code >= 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    var who = doc.RootElement.TryGetProperty("who", out var w) ? w.GetString() ?? "" : "";
                    var what = doc.RootElement.TryGetProperty("what", out var t) ? t.GetString() ?? "" : "";
                    what = what.Replace('\n', ' ').Trim();
                    line = who.Length > 0 && what.Length > 0 ? $"{who}: {what}" : what;
                }
                catch (JsonException)
                {
                    // реплику не разобрали — останется отметка времени
                }
            }
        }
        if (_closed) return;

        var stamp = DateTime.Now.ToString("dd.MM HH:mm");
        var notes = NotesText ?? string.Empty;
        if (notes.Length > 0 && !notes.EndsWith('\n')) notes += "\n";
        if (notes.Length > 0 && !notes.EndsWith("\n\n", StringComparison.Ordinal)) notes += "\n";
        notes += line.Length > 0 ? $"[{stamp}] {line}\n" : $"[{stamp}] ";
        NotesText = notes;
        NotesAppended?.Invoke();
    }
}
