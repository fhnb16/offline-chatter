using System;
using System.IO;
using System.Linq;

namespace OfflineChatter.Core.Images;

/// <summary>
/// Имя при экспорте картинки из галереи. Файл в images/ всегда называется по времени и зерну; если картинка получена
/// правкой чужого файла (первый референс или исходник), при экспорте предлагается его имя с суффиксом «.edited».
/// </summary>
public static class ImageExport
{
    public const string EditedSuffix = ".edited";

    private static readonly string[] Known = { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp" };

    public static bool IsImageExtension(string? ext) =>
        !string.IsNullOrEmpty(ext) && Known.Contains(ext, StringComparer.OrdinalIgnoreCase);

    /// <summary>Имя без расширения для окна сохранения: «img1.webp» → «img1.edited», без исходника — имя файла галереи.</summary>
    public static string SuggestName(string? sourceName, string imagePath)
    {
        var fallback = Path.GetFileNameWithoutExtension(imagePath);
        var name = Sanitize(sourceName);
        if (IsImageExtension(Ext(name))) name = name.Substring(0, name.Length - Ext(name).Length);
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0) return fallback;
        return name.EndsWith(EditedSuffix, StringComparison.OrdinalIgnoreCase) ? name : name + EditedSuffix;
    }

    /// <summary>Расширение исходника («.webp»), чтобы предложить тот же формат; null — если его нет или он не картинка.</summary>
    public static string? SourceExtension(string? sourceName)
    {
        var ext = Ext(Sanitize(sourceName)).ToLowerInvariant();
        return IsImageExtension(ext) ? ext : null;
    }

    /// <summary>
    /// Путь из окна сохранения: расширение, введённое пользователем, сохраняется; «img1.edited» без формата получает
    /// расширение выбранного в списке типа.
    /// </summary>
    public static string EnsureExtension(string path, string filterExtension) =>
        IsImageExtension(Path.GetExtension(path)) ? path : path + filterExtension;

    // Имя из .json могли поправить руками: только последняя часть пути, без запрещённых символов
    private static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var s = name!.Trim();
        var cut = s.LastIndexOfAny(new[] { '\\', '/' });
        if (cut >= 0) s = s.Substring(cut + 1);
        var invalid = Path.GetInvalidFileNameChars();
        return new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static string Ext(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name.Substring(dot) : string.Empty;
    }
}
