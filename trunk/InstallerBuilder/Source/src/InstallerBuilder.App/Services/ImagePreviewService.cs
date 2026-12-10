using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace InstallerBuilder.App.Services;

public sealed record ImagePreviewResult(ImageSource? Image, string Error);

public sealed class ImagePreviewService
{
    private readonly Dictionary<string, (DateTime Modified, long Length, ImageSource Image)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ImagePreviewResult Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new(null, "");
        try
        {
            if (!Path.IsPathFullyQualified(path)) return new(null, "Укажите полный путь к изображению.");
            if (!new[] { ".png", ".jpg", ".jpeg", ".bmp" }.Contains(Path.GetExtension(path).ToLowerInvariant()))
                return new(null, "Поддерживаются PNG, JPG и BMP.");
            var file = new FileInfo(path);
            if (!file.Exists) return new(null, "Изображение не найдено на этом компьютере.");
            if (_cache.TryGetValue(path, out var cached) && cached.Modified == file.LastWriteTimeUtc && cached.Length == file.Length)
                return new(cached.Image, "");

            // OnLoad освобождает файл сразу после декодирования. Ограничиваем размер предпросмотра.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 800;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            if (_cache.Count >= 8) _cache.Clear();
            _cache[path] = (file.LastWriteTimeUtc, file.Length, bitmap);
            return new(bitmap, "");
        }
        catch (Exception ex) when (ex is IOException or FileFormatException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or InvalidOperationException or System.Security.SecurityException)
        {
            return new(null, "Не удалось прочитать изображение. Проверьте формат и доступ к файлу.");
        }
    }
}
