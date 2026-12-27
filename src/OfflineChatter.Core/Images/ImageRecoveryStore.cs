using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using OfflineChatter.Core.Storage;

namespace OfflineChatter.Core.Images;

public sealed record StoredImageJob<T>(string Id, DateTime CreatedUtc, T? Header, bool HasOutput) where T : class;

/// <summary>One protected snapshot per job. Only the small header is decrypted when listing interrupted work.</summary>
public sealed class ImageRecoveryStore
{
    private const int Chunk = 128 * 1024;
    private const long MaxBody = 192L * 1024 * 1024;
    private readonly string _folder;
    private readonly Func<string, string> _protect;
    private readonly Func<string, string> _unprotect;

    public ImageRecoveryStore(AppPaths paths) : this(paths.ImageQueue, Secrets.Protect, Secrets.UnprotectOrEmpty) { }
    internal ImageRecoveryStore(string folder, Func<string, string> protect, Func<string, string> unprotect)
    {
        _folder = folder;
        _protect = protect;
        _unprotect = unprotect;
    }

    private string FileFor(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException(nameof(id));
        return Path.Combine(_folder, id + ".pending");
    }

    public void Save<T>(string id, T header, IReadOnlyList<byte[]> attachments, CancellationToken ct)
    {
        var path = FileFor(id);
        var bytes = attachments.Sum(a => a.LongLength);
        if (bytes > MaxBody || attachments.Count > 64) throw new InvalidDataException();
        Directory.CreateDirectory(_folder);
        if (!HasSpace(_folder, bytes * 3 + 16 * 1024 * 1024)) throw new IOException("Insufficient disk space");
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(file))
            {
                ct.ThrowIfCancellationRequested();
                writer.Write(_protect(JsonConvert.SerializeObject(header)));
                writer.Write(attachments.Count);
                foreach (var bytesIn in attachments)
                {
                    writer.Write(bytesIn.Length);
                    for (int i = 0; i < bytesIn.Length; i += Chunk)
                    {
                        ct.ThrowIfCancellationRequested();
                        writer.Write(_protect(Convert.ToBase64String(bytesIn, i, Math.Min(Chunk, bytesIn.Length - i))));
                    }
                }
                writer.Flush();
                file.Flush(true);
            }
            File.Move(tmp, path);
        }
        finally { File.Delete(tmp); }
    }

    public static bool HasSpace(string folder, long required)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(folder));
        return root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).AvailableFreeSpace >= required;
    }

    public void MarkOutput(string id, string path)
    {
        var file = FileFor(id);
        if (File.Exists(file)) JsonFile.WriteAllTextAtomic(file + ".output", _protect(Path.GetFullPath(path)));
    }

    public bool HasOutput(string id)
    {
        var marker = FileFor(id) + ".output";
        if (!File.Exists(marker)) return false;
        var path = _unprotect(File.ReadAllText(marker));
        return path.Length == 0 || File.Exists(path);
    }

    public void Remove(string id)
    {
        var file = FileFor(id);
        File.Delete(file);
        File.Delete(file + ".output");
    }

    public List<StoredImageJob<T>> List<T>(int days, CancellationToken ct) where T : class
    {
        var result = new List<StoredImageJob<T>>();
        if (!Directory.Exists(_folder)) return result;
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.pending").OrderBy(f => f.LastWriteTimeUtc))
        {
            ct.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(file.Name);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            if (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-Math.Max(1, Math.Min(days, 30))))
            {
                Remove(id);
                continue;
            }
            try
            {
                using var reader = new BinaryReader(file.OpenRead());
                var header = JsonConvert.DeserializeObject<T>(_unprotect(reader.ReadString()));
                result.Add(new(id, file.LastWriteTimeUtc, header, HasOutput(id)));
            }
            catch (Exception ex) when (ex is IOException or JsonException or FormatException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            { result.Add(new(id, file.LastWriteTimeUtc, null, false)); }
        }
        return result;
    }

    public List<byte[]> ReadAttachments(string id, CancellationToken ct)
    {
        if (HasOutput(id)) throw new InvalidOperationException("Output already exists");
        using var reader = new BinaryReader(File.OpenRead(FileFor(id)));
        reader.ReadString();
        int count = reader.ReadInt32();
        if (count < 0 || count > 64) throw new InvalidDataException();
        long remaining = MaxBody;
        var result = new List<byte[]>();
        for (int n = 0; n < count; n++)
        {
            var size = reader.ReadInt32();
            if (size < 0 || size > remaining) throw new InvalidDataException();
            remaining -= size;
            var bytes = new byte[size];
            for (int i = 0; i < size; i += Chunk)
            {
                ct.ThrowIfCancellationRequested();
                var part = Convert.FromBase64String(_unprotect(reader.ReadString()));
                if (part.Length != Math.Min(Chunk, size - i)) throw new InvalidDataException();
                Buffer.BlockCopy(part, 0, bytes, i, part.Length);
            }
            result.Add(bytes);
        }
        return result;
    }
}
