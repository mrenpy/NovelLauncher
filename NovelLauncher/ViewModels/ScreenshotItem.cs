using System;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NovelLauncher.ViewModels;

/// <summary>
/// Скриншот в ленте на странице игры: путь к файлу + миниатюра,
/// которая догружается в фоне. Миниатюрами владеет ThumbnailCache.Screenshots
/// (лимит по памяти) — элемент только показывает их.
/// </summary>
public sealed partial class ScreenshotItem : ObservableObject, IDisposable
{
    public ScreenshotItem(string path, Bitmap? cachedThumbnail = null)
    {
        Path = path;
        _thumbnail = cachedThumbnail;
    }

    /// <summary>Полный путь к файлу скриншота.</summary>
    public string Path { get; }

    [ObservableProperty]
    private Bitmap? _thumbnail;

    /// <summary>Миниатюра сейчас декодируется в фоне.</summary>
    public bool IsLoading { get; set; }

    /// <summary>Контейнер сейчас материализован в VirtualizingStackPanel.</summary>
    public bool IsRealized { get; set; }

    /// <summary>Элемент убран из ленты — пришедшую позже миниатюру не показываем.</summary>
    public bool IsDisposed { get; private set; }

    public void SetThumbnail(Bitmap? bitmap, bool requireRealized = false)
    {
        if (IsDisposed || Thumbnail is not null) return;
        if (requireRealized && !IsRealized) return;
        Thumbnail = bitmap;
    }

    /// <summary>Снимает ссылку на миниатюру при утилизации контейнера, не помечая элемент удалённым.</summary>
    public void ReleaseThumbnail()
    {
        Thumbnail = null;
    }

    public void Dispose()
    {
        IsDisposed = true;
        IsRealized = false;
        Thumbnail = null; // отвязываем от Image; саму картинку держит кэш
    }
}
