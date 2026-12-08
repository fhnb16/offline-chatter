using System;

namespace OfflineChatter.Core.Text;

/// <summary>
/// Поиск по тексту настроек: запрос из нескольких слов подходит, если каждое слово есть в тексте строки настройки.
/// Регистр не важен (русский и английский), «ё» и «е» считаются одной буквой.
/// </summary>
public static class SettingsSearch
{
    /// <summary>Пустой запрос подходит всему.</summary>
    public static bool Matches(string? text, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        if (string.IsNullOrEmpty(text)) return false;
        var haystack = Fold(text!);
        foreach (var word in Fold(query!).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (haystack.IndexOf(word, StringComparison.Ordinal) < 0) return false;
        return true;
    }

    private static string Fold(string s) => s.ToLowerInvariant().Replace('ё', 'е');
}
