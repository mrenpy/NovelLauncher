using System;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovelLauncher.Data;
using NovelLauncher.Helpers;
using NovelLauncher.Models;

namespace NovelLauncher.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    /// <summary>Выставляется из View (окно владеет IStorageProvider).</summary>
    public IStorageProvider? StorageProvider { get; set; }

    /// <summary>Запрос на закрытие окна. Аргумент — результат (true = сохранить).</summary>
    public event EventHandler<bool>? CloseRequested;

    /// <summary>Абсолютный путь к renpy.exe — то, что видит пользователь.</summary>
    [ObservableProperty]
    private string _renPySdkPath = string.Empty;

    /// <summary>Рисовать интерфейс процессором, без видеокарты (применяется после перезапуска).</summary>
    [ObservableProperty]
    private bool _softwareRendering;

    /// <summary>Сочетание, по которому в игре на Ren'Py открывается меню лаунчера.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MenuKeyText), nameof(MenuKeyChanged))]
    private HotKey _menuKey = HotKey.DefaultMenu;

    /// <summary>Сочетание, по которому делается скриншот.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScreenshotKeyText), nameof(ScreenshotKeyChanged))]
    private HotKey _screenshotKey = HotKey.DefaultScreenshot;

    /// <summary>Какое из двух полей сейчас ждёт нажатия.</summary>
    public enum KeyField { None, Menu, Screenshot }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MenuKeyText), nameof(ScreenshotKeyText),
        nameof(CapturingMenuKey), nameof(CapturingScreenshotKey))]
    private KeyField _capturing;

    /// <summary>Почему нажатое сочетание не подошло (под полями, красным).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeyError))]
    private string? _keyError;

    public bool HasKeyError => !string.IsNullOrEmpty(KeyError);

    private const string CaptureText = "Нажмите сочетание…";

    public string MenuKeyText => CapturingMenuKey ? CaptureText : MenuKey.ToString();
    public string ScreenshotKeyText => CapturingScreenshotKey ? CaptureText : ScreenshotKey.ToString();
    public bool CapturingMenuKey => Capturing == KeyField.Menu;
    public bool CapturingScreenshotKey => Capturing == KeyField.Screenshot;
    public bool MenuKeyChanged => MenuKey != HotKey.DefaultMenu;
    public bool ScreenshotKeyChanged => ScreenshotKey != HotKey.DefaultScreenshot;

    /// <summary>Как интерфейс рисуется в этом запуске — подсказка под галочкой.</summary>
    public string CurrentRenderingText => StartupOptions.Current.SoftwareRendering
        ? "Сейчас: процессор."
        : "Сейчас: видеокарта.";

    public SettingsViewModel()
    {
        using var db = new LauncherDbContext();
        var stored = db.AppSettings.Find(SettingKeys.RenPySdkPath)?.Value;
        RenPySdkPath = PathHelper.ToAbsolute(stored);
        SoftwareRendering = string.Equals(db.AppSettings.Find(SettingKeys.RenderMode)?.Value,
            SettingKeys.RenderModeSoftware, StringComparison.OrdinalIgnoreCase);

        // Действующие сочетания: прочитаны из базы при запуске лаунчера.
        MenuKey = HotKeys.Menu;
        ScreenshotKey = HotKeys.Screenshot;
    }

    /// <summary>Щелчок по полю сочетания: начать ждать нажатия; повторный — передумать.</summary>
    [RelayCommand]
    private void CaptureKey(KeyField field)
    {
        Capturing = Capturing == field ? KeyField.None : field;
        if (Capturing != KeyField.None) KeyError = null;
    }

    /// <summary>
    /// Сочетание нажато в поле, которое ждало (или возвращено кнопкой сброса).
    /// Неподходящее не принимается — прежнее остаётся, причина показывается под полями.
    /// </summary>
    public void AssignKey(KeyField field, HotKey key)
    {
        if (field == KeyField.None) return;
        Capturing = KeyField.None;

        var menu = field == KeyField.Menu;
        var problem = key.Problem(menu);
        if (problem is null && key == (menu ? ScreenshotKey : MenuKey))
            problem = $"{key} уже занято: {(menu ? "это скриншот" : "это меню в игре")}.";
        KeyError = problem;
        if (problem is not null) return;

        if (menu) MenuKey = key;
        else ScreenshotKey = key;
    }

    [RelayCommand]
    private void ResetMenuKey() => AssignKey(KeyField.Menu, HotKey.DefaultMenu);

    [RelayCommand]
    private void ResetScreenshotKey() => AssignKey(KeyField.Screenshot, HotKey.DefaultScreenshot);

    [RelayCommand]
    private async Task BrowseRenPy()
    {
        if (StorageProvider is null) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выберите renpy.exe (RenPy SDK)",
            AllowMultiple = false,
            FileTypeFilter = new[] { FilePickerFilters.Exe, FilePickerFileTypes.All }
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            RenPySdkPath = path;
    }

    [RelayCommand]
    private void Save()
    {
        // Если SDK лежит внутри папки лаунчера — сохраним относительный путь (portable).
        var valueToStore = PathHelper.ToRelative(RenPySdkPath);

        using var db = new LauncherDbContext();
        Upsert(db, SettingKeys.RenPySdkPath, valueToStore);
        Upsert(db, SettingKeys.RenderMode,
            SoftwareRendering ? SettingKeys.RenderModeSoftware : SettingKeys.RenderModeGpu);
        Upsert(db, SettingKeys.OverlayMenuKey, MenuKey.Serialize());
        Upsert(db, SettingKeys.ScreenshotKey, ScreenshotKey.Serialize());
        db.SaveChanges();

        // Клавиши действуют сразу, в том числе в играх, которые уже идут.
        HotKeys.Apply(MenuKey, ScreenshotKey);

        CloseRequested?.Invoke(this, true);
    }

    private static void Upsert(LauncherDbContext db, string key, string value)
    {
        var setting = db.AppSettings.Find(key);
        if (setting is null)
            db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else
            setting.Value = value;
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
