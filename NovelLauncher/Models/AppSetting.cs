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

    /// <summary>Способ отрисовки интерфейса: "Gpu" (по умолчанию) или "Software".</summary>
    public const string RenderMode = "RenderMode";

    public const string RenderModeGpu = "Gpu";
    public const string RenderModeSoftware = "Software";

    /// <summary>Клавиши меню оверлея в игре: «модификаторы:код» (см. HotKey). Нет записи — Shift+Tab.</summary>
    public const string OverlayMenuKey = "OverlayMenuKey";

    /// <summary>Клавиша скриншота в том же виде. Нет записи — F12.</summary>
    public const string ScreenshotKey = "ScreenshotKey";
}
