using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using NovelLauncher.Helpers;

namespace NovelLauncher.ViewModels;

/// <summary>Абзац прохождения в окне-компаньоне.</summary>
public partial class GuideParagraph : ObservableObject
{
    public GuideParagraph(GuideLine line)
    {
        Text = line.Text;
        Block = line.Block;
        SpaceBefore = line.SpaceBefore;
        Links = line.Links;
    }

    public string Text { get; }
    public GuideBlock Block { get; }
    public bool SpaceBefore { get; }
    public IReadOnlyList<GuideLink> Links { get; }

    public bool IsHeading => Block == GuideBlock.Heading;
    public bool IsRule => Block == GuideBlock.Rule;
    public bool IsBody => Block is GuideBlock.Text or GuideBlock.Bullet;
    public bool HasLinks => Links.Count > 0;

    /// <summary>Совпадение с поиском.</summary>
    [ObservableProperty]
    private bool _isMatch;

    /// <summary>Текущее совпадение (к нему прокручен текст).</summary>
    [ObservableProperty]
    private bool _isCurrent;

    /// <summary>Здесь упомянут вариант выбора, который сейчас на экране игры.</summary>
    [ObservableProperty]
    private bool _isChoice;

    /// <summary>Текст для сравнения с вариантами выбора (считается при первом обращении).</summary>
    internal string? Normalized;
}

/// <summary>Вариант выбора на экране игры.</summary>
public sealed class ChoiceRow
{
    public required string Text { get; init; }

    /// <summary>Текст из сценария, если игра показывает его иначе (подстановки, перевод).</summary>
    public string? Original { get; init; }
    public bool IsCaption { get; init; }
    public bool Seen { get; init; }

    /// <summary>Игра не показывает этот вариант: условие не выполнено.</summary>
    public bool Hidden { get; init; }

    /// <summary>Вариант уже использован (меню с «set») и больше не предлагается.</summary>
    public bool Used { get; init; }
    public string? Condition { get; init; }
    public string? Effects { get; init; }

    public bool IsOption => !IsCaption;
    public bool HasOriginal => !string.IsNullOrEmpty(Original);
    public bool HasCondition => !string.IsNullOrEmpty(Condition);
    public bool HasEffects => !string.IsNullOrEmpty(Effects);
    public bool IsDimmed => Hidden || Used;
    public string? StateText => Used ? "уже использован" : Hidden ? "сейчас недоступен" : null;
    public bool HasState => StateText is not null;
}

/// <summary>Переменная игры в результатах поиска или в избранном.</summary>
public partial class VarRow : ObservableObject
{
    /// <summary>Длиннее агент значения не присылает: править такое нельзя — обрежется.</summary>
    private const int ShownLimit = 200;

    public VarRow(string path, string key, string type = "", string value = "")
    {
        Path = path;
        Key = key;
        _type = type;
        _value = value;
        _editText = value;
    }

    /// <summary>Путь в привычном виде: mc.stats["love"].</summary>
    public string Path { get; }

    /// <summary>Тот же путь для агента (JSON).</summary>
    public string Key { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBool), nameof(IsEditable), nameof(IsReadOnlyValue), nameof(TypeLabel))]
    private string _type;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOn), nameof(IsEditable), nameof(IsReadOnlyValue), nameof(BoolText))]
    private string _value;

    [ObservableProperty]
    private string _editText;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _error;

    /// <summary>Переменной сейчас нет (другое сохранение, главное меню).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBool), nameof(IsEditable), nameof(IsReadOnlyValue))]
    private bool _missing;

    public bool HasError => !string.IsNullOrEmpty(Error);
    public bool IsBool => Type == "b" && !Missing;
    public bool IsOn => Value == "true";
    public string BoolText => IsOn ? "да" : "нет";

    public bool IsEditable => !Missing && Type is "i" or "f" or "s" && !IsTooLongToEdit;

    /// <summary>Значение показываем, но править не даём (длинный или многострочный текст).</summary>
    public bool IsReadOnlyValue => !Missing && !IsBool && !IsEditable;

    private bool IsTooLongToEdit =>
        Type == "s" && (Value.Length >= ShownLimit || Value.Contains('\n') || Value.Contains('\r'));

    public string TypeLabel => Type switch
    {
        "i" => "целое",
        "f" => "дробное",
        "b" => "да/нет",
        "s" => "текст",
        _ => string.Empty
    };

    /// <summary>Свежее значение из игры. Недописанную правку в поле не затирает.</summary>
    public void Accept(string type, string value)
    {
        var dirty = EditText != Value;
        Missing = false;
        Type = type;
        Value = value;
        if (!dirty) EditText = value;
    }

    public void MarkMissing()
    {
        Missing = true;
        Error = null;
    }
}

/// <summary>Запись журнала правок переменных.</summary>
public sealed record JournalRow(int Index, string Path, string Old, string New)
{
    public string Summary => $"{Path}: {Old} → {New}";
}
