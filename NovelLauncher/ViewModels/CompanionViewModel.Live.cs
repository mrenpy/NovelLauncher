using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelLauncher.Helpers;

namespace NovelLauncher.ViewModels;

// Вкладки «Выборы» и «Переменные»: то, что отвечает запущенная игра.
public partial class CompanionViewModel
{
    // ================================================================ выборы

    /// <summary>Последний ответ игры о выборе: список перестраиваем, только если он изменился.</summary>
    private string? _choicesRaw;

    public ObservableCollection<ChoiceRow> Choices { get; } = new();

    [ObservableProperty]
    private bool _hasChoices;

    /// <summary>Текст вместо списка, когда выбора на экране нет.</summary>
    [ObservableProperty]
    private string _choicesNote = string.Empty;

    /// <summary>Показывать условия, скрытые варианты и то, что вариант меняет.</summary>
    [ObservableProperty]
    private bool _spoilers;

    partial void OnSpoilersChanged(bool value)
    {
        _state.Spoilers = value;
        _choicesRaw = null;
        if (Tab == TabChoices) _ = PollAsync();
    }

    private void ClearChoices()
    {
        _choicesRaw = null;
        if (Choices.Count > 0) Choices.Clear();
        HasChoices = false;
        ChoicesNote = string.Empty;
    }

    private async Task RefreshChoicesAsync(int pid, string menu)
    {
        if (menu.Length == 0)
        {
            ClearChoices();
            _followMenu = string.Empty;
            ChoicesNote = InMainMenu
                ? "Игра в главном меню."
                : "Сейчас выбора нет. Когда в игре появятся варианты, они покажутся здесь.";
            return;
        }

        var (code, text) = await AskAsync(pid, Spoilers ? "choices fx" : "choices");
        if (code < 0 || _closed || text == _choicesRaw) return;

        var parsed = ParseChoices(text, Spoilers);
        if (parsed is null) return;
        _choicesRaw = text;

        Choices.Clear();
        foreach (var row in parsed.Value.Rows)
        {
            // Без подсказок список повторяет то, что видит игрок.
            if (!Spoilers && (row.Hidden || row.Used)) continue;
            Choices.Add(row);
        }
        HasChoices = Choices.Count > 0;
        ChoicesNote = HasChoices
            ? (parsed.Value.More ? "Показаны не все варианты: их слишком много." : string.Empty)
            : "Сейчас выбора нет. Когда в игре появятся варианты, они покажутся здесь.";

        // Прохождение подтягивается к тому же месту — к нему можно сразу перейти.
        FollowGuide(parsed.Value.Menu, parsed.Value.Rows);
    }

    private static (string Menu, List<ChoiceRow> Rows, bool More)? ParseChoices(string json, bool spoilers)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var menu = Str(root, "menu");
            var rows = new List<ChoiceRow>();
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    var text = Str(item, "t");
                    var original = Str(item, "o");
                    string? effects = null;
                    if (spoilers && item.TryGetProperty("fx", out var fx) && fx.ValueKind == JsonValueKind.Array)
                    {
                        var lines = fx.EnumerateArray().Select(e => e.GetString() ?? string.Empty)
                            .Where(l => l.Length > 0).ToList();
                        effects = lines.Count > 0 ? string.Join('\n', lines) : "переменные не меняет";
                    }
                    var caption = Flag(item, "cap");
                    rows.Add(new ChoiceRow
                    {
                        Text = text,
                        Original = original.Length > 0 && original != text ? original : null,
                        IsCaption = caption,
                        Seen = Flag(item, "seen"),
                        Used = Flag(item, "used"),
                        Hidden = !caption && item.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.False,
                        Condition = spoilers ? NullIfEmpty(Str(item, "c")) : null,
                        Effects = caption ? null : effects
                    });
                }
            }
            return (menu, rows, Flag(root, "more"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool Flag(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.True;

    private static int Int(JsonElement element, string name, int fallback = 0) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
            ? n
            : fallback;

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    // ============================================================ переменные

    private const string VarHintAfterEdit =
        "Изменили значение — пролистните одну реплику, потом сохраняйтесь: так игра его запомнит.";

    private int _varNext = -1;

    public ObservableCollection<VarRow> VarResults { get; } = new();
    public ObservableCollection<VarRow> Favorites { get; } = new();
    public ObservableCollection<JournalRow> Journal { get; } = new();

    /// <summary>Что искать: число — по значению, иначе — по части имени.</summary>
    [ObservableProperty]
    private string _varQuery = string.Empty;

    [ObservableProperty]
    private string _varStatus = string.Empty;

    /// <summary>Идёт поиск: кнопки поиска и отсева ждут.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSearchVars))]
    private bool _varBusy;

    /// <summary>Есть найденное — его можно отсеивать дальше.</summary>
    [ObservableProperty]
    private bool _canRefine;

    [ObservableProperty]
    private bool _hasMoreVars;

    [ObservableProperty]
    private bool _hasVarResults;

    [ObservableProperty]
    private bool _hasFavorites;

    [ObservableProperty]
    private bool _hasJournal;

    /// <summary>Подсказка после правки («пролистните реплику…»).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVarHint))]
    private string _varHint = string.Empty;

    public bool HasVarHint => VarHint.Length > 0;
    public bool CanSearchVars => !VarBusy;

    private async Task OpenVarsAsync()
    {
        HasFavorites = Favorites.Count > 0;
        // Дожидаемся первого ответа игры: без связи спрашивать нечего.
        for (var i = 0; i < 30 && !_closed && Tab == TabVars && !IsLinkReady; i++)
            await Task.Delay(100);
        if (_closed || Tab != TabVars || ReadyPid() is not { } pid) return;
        await RefreshFavoritesAsync(pid);
        await LoadJournalAsync(pid);
    }

    [RelayCommand]
    private async Task SearchVars()
    {
        var query = VarQuery.Trim();
        if (query.Length == 0)
        {
            VarStatus = "Введите число (например, сколько сейчас денег) или часть имени переменной.";
            return;
        }
        var json = IsNumber(query)
            ? JsonSerializer.Serialize(new { op = "new", value = query })
            : JsonSerializer.Serialize(new { op = "name", q = query });
        await ScanAsync(json);
    }

    /// <summary>Запомнить все числа игры — чтобы потом отсеять по «выросло / упало».</summary>
    [RelayCommand]
    private Task SnapshotVars() => ScanAsync("{\"op\":\"new\"}");

    /// <summary>Отсев найденного: eq (равно числу из поля), up, down, changed, same.</summary>
    [RelayCommand]
    private async Task RefineVars(string? cmp)
    {
        if (string.IsNullOrEmpty(cmp)) return;
        var payload = new JsonObject
        {
            ["op"] = "next",
            ["cmp"] = cmp,
        };
        if (cmp == "eq")
        {
            var query = VarQuery.Trim();
            if (!IsNumber(query))
            {
                VarStatus = "Введите в поле число, которое значение показывает сейчас, и нажмите «Равно» ещё раз.";
                return;
            }
            payload["value"] = query;
        }
        await ScanAsync(payload.ToJsonString());
    }

    private static bool IsNumber(string text) =>
        double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private async Task ScanAsync(string json)
    {
        if (VarBusy) return;
        if (ReadyPid() is not { } pid)
        {
            VarStatus = "Игра не на связи.";
            return;
        }

        VarBusy = true;
        VarHint = string.Empty;
        try
        {
            var (code, text) = await AskAsync(pid, "vars " + json);
            if (code < 0)
            {
                VarStatus = "Игра не ответила. Попробуйте ещё раз.";
                return;
            }

            // Поиск идёт порциями в самой игре: ждём, пока она закончит.
            for (var i = 0; i < 400 && !_closed; i++)
            {
                bool busy;
                int scanned;
                using (var doc = JsonDocument.Parse(text))
                {
                    var error = Str(doc.RootElement, "err");
                    if (error.Length > 0)
                    {
                        VarStatus = error;
                        return;
                    }
                    busy = Flag(doc.RootElement, "busy");
                    scanned = Int(doc.RootElement, "scanned");
                }
                if (!busy) break;

                VarStatus = $"Ищу… просмотрено значений: {scanned}";
                await Task.Delay(150);
                (code, text) = await AskAsync(pid, "vars {\"op\":\"status\"}");
                if (code < 0)
                {
                    VarStatus = "Игра перестала отвечать. Попробуйте ещё раз.";
                    return;
                }
            }
            if (_closed) return;
            await LoadVarPageAsync(pid, 0, replace: true);
        }
        catch (JsonException)
        {
            VarStatus = "Игра ответила непонятно. Попробуйте ещё раз.";
        }
        finally
        {
            VarBusy = false;
        }
    }

    private async Task LoadVarPageAsync(int pid, int from, bool replace)
    {
        var cmd = "vars " + JsonSerializer.Serialize(new { op = "list", from });
        var (code, text) = await AskAsync(pid, cmd);
        if (code < 0 || _closed)
        {
            if (code < 0) VarStatus = "Игра не ответила. Попробуйте ещё раз.";
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (replace) VarResults.Clear();
            foreach (var row in ReadRows(root))
            {
                row.IsFavorite = Favorites.Any(f => f.Key == row.Key);
                VarResults.Add(row);
            }

            var found = Int(root, "n");
            _varNext = Int(root, "next", -1);
            HasMoreVars = _varNext >= 0;
            HasVarResults = VarResults.Count > 0;
            CanRefine = found > 0;
            VarStatus = found == 0
                ? "Ничего не нашлось."
                : $"Найдено: {found}" + (Flag(root, "trunc") ? " — показано не всё, уточните запрос" : string.Empty);
        }
        catch (JsonException)
        {
            VarStatus = "Игра ответила непонятно. Попробуйте ещё раз.";
        }
    }

    /// <summary>Строки переменных из ответа агента (items: p, v, t, k).</summary>
    private static List<VarRow> ReadRows(JsonElement root)
    {
        var rows = new List<VarRow>();
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return rows;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("k", out var key)) continue;
            // Путь уходит обратно в игру как есть; сериализатор оставляет в нём только ASCII.
            rows.Add(new VarRow(Str(item, "p"), JsonSerializer.Serialize(key), Str(item, "t"), Str(item, "v")));
        }
        return rows;
    }

    [RelayCommand]
    private async Task MoreVars()
    {
        if (_varNext < 0 || ReadyPid() is not { } pid) return;
        await LoadVarPageAsync(pid, _varNext, replace: false);
    }

    /// <summary>Перечитать значения найденного (после игры они могли измениться).</summary>
    [RelayCommand]
    private async Task RefreshVars()
    {
        if (ReadyPid() is not { } pid) return;
        if (HasVarResults || CanRefine) await LoadVarPageAsync(pid, 0, replace: true);
        await RefreshFavoritesAsync(pid);
    }

    /// <summary>Записать в игру значение из поля строки.</summary>
    [RelayCommand]
    private Task ApplyVar(VarRow? row) =>
        row is null || !row.IsEditable ? Task.CompletedTask : SetVarAsync(row, row.EditText ?? string.Empty);

    /// <summary>Переключить «да/нет».</summary>
    [RelayCommand]
    private Task ToggleVar(VarRow? row) =>
        row is null || !row.IsBool ? Task.CompletedTask : SetVarAsync(row, row.IsOn ? "false" : "true");

    private async Task SetVarAsync(VarRow row, string value)
    {
        if (ReadyPid() is not { } pid)
        {
            row.Error = "Игра не на связи.";
            return;
        }
        if (value.Length > 2000)
        {
            row.Error = "Слишком длинное значение.";
            return;
        }

        if (!TryParseKeyArray(row.Key, out var keyNode))
        {
            row.Error = "Некорректный путь переменной.";
            return;
        }
        var payload = new JsonObject
        {
            ["op"] = "set",
            ["key"] = keyNode,
            ["value"] = value,
        };
        var (code, text) = await AskAsync(pid, "vars " + payload.ToJsonString());
        if (_closed) return;
        if (code < 0)
        {
            row.Error = "Игра не ответила. Попробуйте ещё раз.";
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!Flag(root, "ok"))
            {
                var message = Str(root, "msg");
                row.Error = message.Length > 0 ? message : "Не получилось изменить значение.";
                return;
            }

            var type = Str(root, "t");
            var shown = Str(root, "v");
            // Одна и та же переменная может стоять и в найденном, и в избранном.
            foreach (var same in VarResults.Concat(Favorites).Where(r => r.Key == row.Key))
            {
                same.Error = null;
                same.Accept(type, shown);
                same.EditText = shown;
            }
            VarHint = VarHintAfterEdit;
        }
        catch (JsonException)
        {
            row.Error = "Игра ответила непонятно.";
            return;
        }
        await LoadJournalAsync(pid);
    }

    [RelayCommand]
    private void ToggleFavorite(VarRow? row)
    {
        if (row is null) return;
        var existing = Favorites.FirstOrDefault(f => f.Key == row.Key);
        if (existing is not null)
        {
            Favorites.Remove(existing);
        }
        else
        {
            if (Favorites.Count >= 60)
            {
                VarStatus = "В избранном уже 60 переменных — уберите лишние.";
                return;
            }
            var copy = new VarRow(row.Path, row.Key, row.Type, row.Value) { IsFavorite = true };
            if (row.Missing) copy.MarkMissing();
            Favorites.Add(copy);
        }

        var isFavorite = existing is null;
        foreach (var same in VarResults.Where(r => r.Key == row.Key)) same.IsFavorite = isFavorite;
        HasFavorites = Favorites.Count > 0;
        _state.Favorites = Favorites.Select(f => new VarFavorite { Path = f.Path, Key = f.Key }).ToList();
    }

    /// <summary>Разбирает сохранённый JSON-путь переменной; принимает только корректный массив.</summary>
    private static bool TryParseKeyArray(string? rawKey, out JsonArray? keyArray)
    {
        keyArray = null;
        if (string.IsNullOrWhiteSpace(rawKey)) return false;
        try
        {
            if (JsonNode.Parse(rawKey) is JsonArray arr && arr.Count >= 2)
            {
                keyArray = arr;
                return true;
            }
        }
        catch (JsonException)
        {
            // Повреждённый ключ в state.json — игнорируем.
        }
        return false;
    }

    /// <summary>Свежие значения избранного (пока открыта вкладка — раз в две секунды).</summary>
    private async Task RefreshFavoritesAsync(int pid)
    {
        HasFavorites = Favorites.Count > 0;
        if (Favorites.Count == 0) return;

        var rows = Favorites.ToList();
        var keys = new JsonArray();
        var validRows = new List<VarRow>(rows.Count);
        foreach (var row in rows)
        {
            if (TryParseKeyArray(row.Key, out var keyArray))
            {
                keys.Add(keyArray);
                validRows.Add(row);
            }
            else
            {
                row.MarkMissing();
            }
        }
        if (validRows.Count == 0) return;

        var payload = new JsonObject
        {
            ["op"] = "get",
            ["keys"] = keys,
        };
        var cmd = "vars " + payload.ToJsonString();
        if (cmd.Length > 30000) return; // не помещается в одну команду агенту

        var (code, text) = await AskAsync(pid, cmd);
        if (code < 0 || _closed) return;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array) return;
            var i = 0;
            foreach (var item in items.EnumerateArray())
            {
                if (i >= validRows.Count) break;
                var row = validRows[i++];
                if (item.ValueKind == JsonValueKind.Object) row.Accept(Str(item, "t"), Str(item, "v"));
                else row.MarkMissing();
            }
        }
        catch (JsonException)
        {
            // следующий опрос попробует снова
        }
    }

    private async Task LoadJournalAsync(int pid)
    {
        var (code, text) = await AskAsync(pid, "vars {\"op\":\"journal\"}");
        if (code < 0 || _closed) return;
        try
        {
            using var doc = JsonDocument.Parse(text);
            Journal.Clear();
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                // Новые правки — сверху.
                foreach (var item in items.EnumerateArray().Reverse())
                    Journal.Add(new JournalRow(Int(item, "i", -1), Str(item, "p"), Str(item, "old"), Str(item, "new")));
            }
            HasJournal = Journal.Count > 0;
        }
        catch (JsonException)
        {
            // журнал не обязателен
        }
    }

    /// <summary>Вернуть переменной значение, которое было до правки.</summary>
    [RelayCommand]
    private async Task UndoJournal(JournalRow? entry)
    {
        if (entry is null || ReadyPid() is not { } pid) return;
        var cmd = "vars " + JsonSerializer.Serialize(new { op = "undo", i = entry.Index });
        var (code, text) = await AskAsync(pid, cmd);
        if (_closed) return;
        var ok = false;
        if (code >= 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                ok = Flag(doc.RootElement, "ok");
                if (!ok) VarStatus = Str(doc.RootElement, "msg");
            }
            catch (JsonException)
            {
                // ниже покажем общий текст
            }
        }
        if (!ok && VarStatus.Length == 0) VarStatus = "Не получилось вернуть значение.";
        if (ok) VarHint = VarHintAfterEdit;

        await LoadJournalAsync(pid);
        await RefreshFavoritesAsync(pid);
        if (HasVarResults) await LoadVarPageAsync(pid, 0, replace: true);
    }
}
