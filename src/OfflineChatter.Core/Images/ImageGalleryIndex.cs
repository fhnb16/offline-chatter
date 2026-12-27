using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace OfflineChatter.Core.Images;

public sealed record ImageGalleryFile(string Id, string Path, string Caption);
public sealed record ImageGalleryPage(IReadOnlyList<ImageGalleryFile> Items, bool HasMore);

/// <summary>Rebuildable, per-day in-memory index. Only visit as many day folders as a client requests.</summary>
public sealed class ImageGalleryIndex
{
    private sealed record Day(DateTime Changed, ImageGalleryFile[] Files);
    private readonly Dictionary<string, Day> _days = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageGalleryFile> _published = new();
    private readonly object _gate = new();
    private static readonly Regex DayName = new(@"\A\d{4}-\d{2}-\d{2}\z");
    private static readonly Regex Output = new(@"\A[0-9]{6,9}--?[0-9]+-[0-9]+\.png\z");
    private string? _root;

    public static string Key(string value)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value)), 0, 16).Replace("-", "").ToLowerInvariant();
    }

    public static string Thumbnail(string cache, string path)
    {
        var file = new FileInfo(path);
        return Path.Combine(cache, "image-thumbs", Key(file.FullName + "|" + file.LastWriteTimeUtc.Ticks + "|" + file.Length) + ".png");
    }

    public ImageGalleryFile? Resolve(string id)
    {
        lock (_gate) return _published.TryGetValue(id, out var item) ? item : null;
    }

    public void Invalidate(string path)
    {
        lock (_gate)
        {
            _days.Remove(Path.GetDirectoryName(path)!);
            _published.Remove(Key(path));
        }
    }

    public ImageGalleryPage Page(string folder, string? after, int count, bool web, CancellationToken ct)
    {
        if (count < 1 || count > 100) throw new ArgumentOutOfRangeException(nameof(count));
        var items = new List<ImageGalleryFile>();
        if (!Directory.Exists(folder)) return new(items, false);
        var root = new DirectoryInfo(folder);
        var days = root.EnumerateDirectories().Where(d => DayName.IsMatch(d.Name) && (d.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(d => d.Name, StringComparer.Ordinal);
        // Keep legacy single-directory outputs available on the PC only.
        foreach (var day in web ? days.AsEnumerable() : days.Concat(new[] { root }))
        {
            ct.ThrowIfCancellationRequested();
            Day? entry;
            lock (_gate)
            {
                if (_root != root.FullName)
                {
                    _root = root.FullName;
                    _days.Clear();
                    _published.Clear();
                }
                _days.TryGetValue(day.FullName, out entry);
            }
            if (entry == null || day.LastWriteTimeUtc != entry.Changed)
            {
                try
                {
                    var files = day.EnumerateFiles("*.png").Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
                        .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal)
                        .Select(f => new ImageGalleryFile(Key(f.FullName), f.FullName, Path.GetFileNameWithoutExtension(f.Name))).ToArray();
                    entry = new Day(day.LastWriteTimeUtc, files);
                    lock (_gate) _days[day.FullName] = entry;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            }
            foreach (var file in entry.Files)
            {
                if (after != null)
                {
                    if (file.Id == after) after = null;
                    continue;
                }
                if (web && !Output.IsMatch(Path.GetFileName(file.Path))) continue;
                if (items.Count == count) return new(items, true);
                items.Add(file);
                if (web) lock (_gate) _published[file.Id] = file;
            }
        }
        if (after != null) throw new FileNotFoundException("Gallery cursor expired");
        return new(items, false);
    }
}
