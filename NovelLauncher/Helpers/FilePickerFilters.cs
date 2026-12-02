using Avalonia.Platform.Storage;

namespace NovelLauncher.Helpers;

/// <summary>Общие фильтры для file picker'ов.</summary>
public static class FilePickerFilters
{
    public static readonly FilePickerFileType Images = new("Изображения")
    {
        Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.ico" }
    };

    public static readonly FilePickerFileType Exe = new("Исполняемый файл")
    {
        Patterns = new[] { "*.exe" }
    };
}
