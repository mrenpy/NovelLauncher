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
    }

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
        db.SaveChanges();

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
