using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Avalonia.Media.Imaging;

namespace NovelLauncher.Helpers;

/// <summary>
/// Кэш миниатюр с лимитом по памяти (вытесняются самые давно показанные).
///
/// Вытесненные картинки не освобождаются явно: миниатюра может ещё
/// показываться в каком-нибудь Image. Когда ссылок не останется,
/// их память вернёт сборщик мусора (у Bitmap Avalonia есть финализатор).
/// Потокобезопасен: читать и грузить можно из любых потоков.
/// </summary>
public sealed class ThumbnailCache
{
    /// <summary>Иконки списка, карточки «Похожих», превью в редакторе и статистике.</summary>
    public static ThumbnailCache Ui { get; } = new(32L * 1024 * 1024);

    /// <summary>Миниатюры ленты скриншотов.</summary>
    public static ThumbnailCache Screenshots { get; } = new(32L * 1024 * 1024);

    private static double _displayScale = 1.5;

    /// <summary>
    /// Сколько физических пикселей приходится на 1 DIP разметки миниатюр:
    /// масштаб DPI × масштаб Viewbox главного окна (не меньше DPI — для
    /// окон без Viewbox). Пока окно его не сообщило — 1.5.
    /// Выставляет MainWindow; читается из любых потоков.
    /// </summary>
    public static double DisplayScale
    {
        get => Volatile.Read(ref _displayScale);
        set
        {
            var clamped = Math.Clamp(value, 0.5, 8.0);
            var quantized = Math.Ceiling(clamped * 4.0) / 4.0;
            Volatile.Write(ref _displayScale, quantized);
        }
    }

    /// <summary>
    /// Запас над экранным размером. Миниатюра ровно «пиксель в пиксель»
    /// после сжатия с мип-мапами выходит мягче, чем было; с запасом ×1.5
    /// последнее уменьшение делает видеокарта — чёткость как раньше
    /// (проверено попиксельным сравнением снимков окна).
    /// </summary>
    private const double Oversample = 1.5;

    /// <summary>Рамка в пикселях для показа в рамке dipW×dipH DIP при текущем масштабе.</summary>
    public static (int Width, int Height) PixelBox(double dipW, double dipH)
    {
        var s = DisplayScale * Oversample;
        return (Math.Max(1, (int)Math.Ceiling(dipW * s)), Math.Max(1, (int)Math.Ceiling(dipH * s)));
    }

    private readonly long _budgetBytes;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _index = new();
    private readonly LinkedList<Entry> _order = new(); // начало — самые свежие
    private long _bytes;

    private sealed record Entry(string Key, Bitmap Bitmap, long Bytes);

    private ThumbnailCache(long budgetBytes) => _budgetBytes = budgetBytes;

    /// <summary>Ключ: путь + время записи (заменённый файл перечитается) + рамка.</summary>
    private static string KeyFor(string fullPath, int boxW, int boxH) =>
        $"{fullPath}|{File.GetLastWriteTimeUtc(fullPath).Ticks}|{boxW}x{boxH}";

    /// <summary>Уже готовая миниатюра или null — без декодирования.</summary>
    public Bitmap? TryGet(string fullPath, int boxW, int boxH)
    {
        var key = KeyFor(fullPath, boxW, boxH);
        lock (_lock)
        {
            if (!_index.TryGetValue(key, out var node)) return null;
            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Bitmap;
        }
    }

    /// <summary>Миниатюра из кэша или декодированная сейчас (в вызывающем потоке).</summary>
    public Bitmap? GetOrLoad(string fullPath, int boxW, int boxH)
    {
        var key = KeyFor(fullPath, boxW, boxH);
        lock (_lock)
        {
            if (_index.TryGetValue(key, out var hit))
            {
                _order.Remove(hit);
                _order.AddFirst(hit);
                return hit.Value.Bitmap;
            }
        }

        var bitmap = ImageDecoder.LoadThumbnail(fullPath, boxW, boxH);
        if (bitmap is null) return null;

        var bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
        Bitmap? racedBitmap = null;
        lock (_lock)
        {
            if (_index.TryGetValue(key, out var raced))
            {
                racedBitmap = raced.Value.Bitmap;
            }
            else
            {
                _index[key] = _order.AddFirst(new Entry(key, bitmap, bytes));
                _bytes += bytes;

                while (_bytes > _budgetBytes && _order.Last is { } last && last != _order.First)
                {
                    _order.RemoveLast();
                    _index.Remove(last.Value.Key);
                    _bytes -= last.Value.Bytes;
                }
            }
        }
        if (racedBitmap is not null)
        {
            // Параллельная загрузка успела раньше — освобождаем лишнюю, никуда не привязанную копию сразу.
            bitmap.Dispose();
            return racedBitmap;
        }
        return bitmap;
    }
}
