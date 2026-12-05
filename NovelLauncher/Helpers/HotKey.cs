using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using Avalonia.Input;
using NovelLauncher.Data;
using NovelLauncher.Models;

namespace NovelLauncher.Helpers;

/// <summary>
/// Сочетание клавиш: виртуальный код клавиши Windows и Ctrl / Alt / Shift.
/// Одинаково понимается хуком лаунчера (скриншот) и DLL оверлея (меню в игре).
/// </summary>
public readonly record struct HotKey(int Vk, bool Ctrl, bool Alt, bool Shift)
{
    /// <summary>Меню оверлея в игре: Shift+Tab.</summary>
    public static readonly HotKey DefaultMenu = new(0x09, false, false, true);

    /// <summary>Скриншот: F12.</summary>
    public static readonly HotKey DefaultScreenshot = new(0x7B, false, false, false);

    /// <summary>Биты модификаторов — те же, что ждёт DLL оверлея: 1 Ctrl, 2 Alt, 4 Shift.</summary>
    public int Mods => (Ctrl ? 1 : 0) | (Alt ? 2 : 0) | (Shift ? 4 : 0);

    /// <summary>Одно число: код клавиши и модификаторы (для атомарного чтения из хука).</summary>
    public int Packed => Vk | (Mods << 16);

    public static HotKey FromPacked(int packed) =>
        new(packed & 0xFFFF, (packed & 0x10000) != 0, (packed & 0x20000) != 0, (packed & 0x40000) != 0);

    /// <summary>Запись в настройках: «модификаторы:код», например «4:9» — Shift+Tab.</summary>
    public string Serialize() => string.Create(CultureInfo.InvariantCulture, $"{Mods}:{Vk}");

    public static bool TryParse(string? text, out HotKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var mods)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var vk)
            || mods > 7 || vk is <= 0 or > 0xFE)
            return false;
        key = new HotKey(vk, (mods & 1) != 0, (mods & 2) != 0, (mods & 4) != 0);
        return true;
    }

    /// <summary>«Ctrl+Shift+F5» — как сочетание показывается пользователю.</summary>
    public override string ToString() =>
        (Ctrl ? "Ctrl+" : string.Empty) + (Alt ? "Alt+" : string.Empty) + (Shift ? "Shift+" : string.Empty)
        + KeyName(Vk);

    /// <summary>Название клавиши по её коду (как на клавиатуре с латинской раскладкой).</summary>
    public static string KeyName(int vk) => vk switch
    {
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x13 => "Pause",
        0x14 => "Caps Lock",
        0x1B => "Esc",
        0x20 => "Пробел",
        0x21 => "Page Up",
        0x22 => "Page Down",
        0x23 => "End",
        0x24 => "Home",
        0x25 => "←",
        0x26 => "↑",
        0x27 => "→",
        0x28 => "↓",
        0x2C => "Print Screen",
        0x2D => "Insert",
        0x2E => "Delete",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => "Num " + (vk - 0x60),
        0x6A => "Num *",
        0x6B => "Num +",
        0x6D => "Num -",
        0x6E => "Num .",
        0x6F => "Num /",
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        0x90 => "Num Lock",
        0x91 => "Scroll Lock",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => string.Create(CultureInfo.InvariantCulture, $"клавиша {vk}"),
    };

    /// <summary>
    /// Код клавиши Windows по клавише Avalonia; 0 — клавиша не годится
    /// (модификатор сам по себе, мультимедийная и т. п.).
    /// </summary>
    public static int VkFromKey(Key key) => key switch
    {
        Key.Back => 0x08,
        Key.Tab => 0x09,
        Key.Enter => 0x0D,
        Key.Pause => 0x13,
        Key.CapsLock => 0x14,
        Key.Escape => 0x1B,
        Key.Space => 0x20,
        Key.PageUp => 0x21,
        Key.PageDown => 0x22,
        Key.End => 0x23,
        Key.Home => 0x24,
        Key.Left => 0x25,
        Key.Up => 0x26,
        Key.Right => 0x27,
        Key.Down => 0x28,
        Key.PrintScreen => 0x2C,
        Key.Insert => 0x2D,
        Key.Delete => 0x2E,
        >= Key.D0 and <= Key.D9 => 0x30 + (key - Key.D0),
        >= Key.A and <= Key.Z => 0x41 + (key - Key.A),
        >= Key.NumPad0 and <= Key.NumPad9 => 0x60 + (key - Key.NumPad0),
        Key.Multiply => 0x6A,
        Key.Add => 0x6B,
        Key.Subtract => 0x6D,
        Key.Decimal => 0x6E,
        Key.Divide => 0x6F,
        >= Key.F1 and <= Key.F24 => 0x70 + (key - Key.F1),
        Key.NumLock => 0x90,
        Key.Scroll => 0x91,
        Key.OemSemicolon => 0xBA,
        Key.OemPlus => 0xBB,
        Key.OemComma => 0xBC,
        Key.OemMinus => 0xBD,
        Key.OemPeriod => 0xBE,
        Key.OemQuestion => 0xBF,
        Key.OemTilde => 0xC0,
        Key.OemOpenBrackets => 0xDB,
        Key.OemPipe => 0xDC,
        Key.OemCloseBrackets => 0xDD,
        Key.OemQuotes => 0xDE,
        _ => 0,
    };

    /// <summary>Служебная клавиша: сама по себе текста не набирает и в играх обычно свободна.</summary>
    private bool IsFunctionKey => Vk is >= 0x70 and <= 0x87 or 0x13 or 0x91 or 0x2D;

    /// <summary>Клавиша, которой набирают текст: буква, цифра, пробел, знак.</summary>
    private bool IsTypingKey =>
        Vk is 0x20 or (>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x5A) or (>= 0x60 and <= 0x6F) or (>= 0xBA and <= 0xDE);

    /// <summary>
    /// Почему сочетание не годится; null — годится. <paramref name="forMenu"/> —
    /// для меню оверлея: его клавишу перехватывает окно игры, и там ограничений больше.
    /// </summary>
    public string? Problem(bool forMenu)
    {
        if (Vk <= 0 || KeyName(Vk).StartsWith("клавиша", StringComparison.Ordinal))
            return "Эту клавишу назначить нельзя.";
        if (forMenu && Vk == 0x2C)
            return "Print Screen для меню не подходит: Windows не сообщает игре о его нажатии.";
        if (!Ctrl && !Alt && !Shift && !IsFunctionKey && !(Vk == 0x2C && !forMenu))
            return "Одну такую клавишу игра использует сама. Возьмите F1–F12 или добавьте Ctrl, Alt или Shift.";
        if (Shift && !Ctrl && !Alt && IsTypingKey)
            return "Shift с буквой или цифрой нужен для набора текста. Добавьте Ctrl или Alt.";
        if (Alt && !Ctrl && Vk is 0x09 or 0x1B or 0x20 or 0x73)
            return $"{this} занято Windows.";
        if (Ctrl && Vk == 0x1B)
            return $"{this} занято Windows.";
        if (Ctrl && Alt && Vk == 0x2E)
            return $"{this} занято Windows.";
        return null;
    }
}

/// <summary>
/// Действующие сочетания клавиш. Читаются из настроек при запуске и меняются
/// окном «Настройки»; хук скриншота читает их из своего потока, поэтому
/// хранятся одним числом.
/// </summary>
public static class HotKeys
{
    private static int _menu = HotKey.DefaultMenu.Packed;
    private static int _screenshot = HotKey.DefaultScreenshot.Packed;

    /// <summary>Меню оверлея в игре (только Ren'Py).</summary>
    public static HotKey Menu => HotKey.FromPacked(Volatile.Read(ref _menu));

    /// <summary>Скриншот.</summary>
    public static HotKey Screenshot => HotKey.FromPacked(Volatile.Read(ref _screenshot));

    /// <summary>Сочетания изменились (вызывается в потоке, который их поменял).</summary>
    public static event Action? Changed;

    /// <summary>Читает сочетания из базы; чего нет или что испорчено — по умолчанию.</summary>
    public static void Load()
    {
        try
        {
            using var db = new LauncherDbContext();
            var menu = Read(db, SettingKeys.OverlayMenuKey, HotKey.DefaultMenu, true);
            var shot = Read(db, SettingKeys.ScreenshotKey, HotKey.DefaultScreenshot, false);
            if (menu == shot)
            {
                menu = HotKey.DefaultMenu;
                shot = HotKey.DefaultScreenshot;
            }
            Volatile.Write(ref _menu, menu.Packed);
            Volatile.Write(ref _screenshot, shot.Packed);
        }
        catch (Exception ex)
        {
            AppLog.Info($"Клавиши: настройки не прочитаны ({ex.Message}), действуют Shift+Tab и F12.");
        }
    }

    private static HotKey Read(LauncherDbContext db, string key, HotKey fallback, bool forMenu)
    {
        var stored = db.AppSettings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefault();
        return HotKey.TryParse(stored, out var parsed) && parsed.Problem(forMenu) is null ? parsed : fallback;
    }

    /// <summary>Новые сочетания (уже записанные в базу) начинают действовать.</summary>
    public static void Apply(HotKey menu, HotKey screenshot)
    {
        var changed = menu != Menu || screenshot != Screenshot;
        Volatile.Write(ref _menu, menu.Packed);
        Volatile.Write(ref _screenshot, screenshot.Packed);
        if (changed) Changed?.Invoke();
    }
}
