namespace NovelLauncher.Models;

/// <summary>
/// Простое key-value хранилище настроек приложения (например, путь к renpy.exe).
/// </summary>
public class AppSetting
{
    public string Key { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;
}

public static class SettingKeys
{
    /// <summary>Глобальный путь к renpy.exe (RenPy SDK).</summary>
    public const string RenPySdkPath = "RenPySdkPath";
}
