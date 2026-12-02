namespace NovelLauncher.ViewModels;

public enum SortMode
{
    TitleAsc,
    TitleDesc,
    PlayTimeDesc,
    AddedDesc
}

/// <summary>Опция выпадающего списка сортировки. Short — компактная подпись.</summary>
public sealed record SortOption(string Label, string Short, SortMode Mode);
