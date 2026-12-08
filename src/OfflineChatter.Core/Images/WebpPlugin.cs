using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Net;

namespace OfflineChatter.Core.Images;

/// <summary>
/// Необязательный модуль сохранения в WebP: cwebp.exe из официальной сборки libwebp (Google).
/// В Windows нет кодировщика WebP, а NuGet-обёртки тянут нативные DLL в exe; отдельная утилита
/// скачивается только по желанию пользователя и не увеличивает поставку.
/// </summary>
public sealed class WebpPlugin
{
    public const string Version = "1.6.0";
    public const string Url = "https://storage.googleapis.com/downloads.webmproject.org/releases/webp/libwebp-" + Version + "-windows-x64.zip";
    /// <summary>SHA-256 архива: принимается только тот файл, который был проверен при добавлении модуля.</summary>
    public const string Sha256 = "48886f506b21f62e4661f0f4cbfca19800897c385128e8902542d29a950c93f1";
    public const string ZipEntry = "libwebp-" + Version + "-windows-x64/bin/cwebp.exe";
    /// <summary>Примерный размер загрузки для подписи кнопки.</summary>
    public const long DownloadBytes = 4_106_264;

    public WebpPlugin(string folder) => Folder = folder;

    public string Folder { get; }
    public string ExePath => Path.Combine(Folder, "cwebp.exe");

    /// <summary>Сборка Google только 64-битная.</summary>
    public static bool IsSupported => Environment.Is64BitOperatingSystem;

    public bool IsInstalled => File.Exists(ExePath);

    public async Task InstallAsync(HttpService http, CancellationToken ct)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("WebP plugin needs 64-bit Windows");
        Directory.CreateDirectory(Folder);
        var zip = Path.Combine(Folder, "libwebp.zip.part");
        try
        {
            using (var response = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Url), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                    throw new HttpStatusException(response.StatusCode, Url, string.Empty);
                using var src = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var dst = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
            }
            if (!HashMatches(zip, Sha256))
                throw new InvalidDataException("libwebp archive checksum mismatch");
            ExtractCwebp(zip, Folder);
            Log.Info("Images", "WebP plugin installed", new { Version });
        }
        finally
        {
            TryDelete(zip);
        }
    }

    public void Remove()
    {
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
    }

    public static bool HashMatches(string path, string expectedHex)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        var hex = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", string.Empty);
        return string.Equals(hex, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Достать из архива только cwebp.exe (через временный файл, чтобы не оставить обрезанный exe).</summary>
    public static void ExtractCwebp(string zipPath, string folder)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry(ZipEntry) ?? throw new InvalidDataException("cwebp.exe not found in archive");
        var target = Path.Combine(folder, "cwebp.exe");
        var tmp = target + ".tmp";
        entry.ExtractToFile(tmp, overwrite: true);
        if (File.Exists(target)) File.Delete(target);
        File.Move(tmp, target);
    }

    /// <summary>Аргументы cwebp: качество для цвета, прозрачность без потерь, без метаданных.</summary>
    public static string BuildArgs(string input, string output, int quality)
    {
        quality = Math.Max(0, Math.Min(100, quality));
        return $"-quiet -q {quality} -alpha_q 100 -metadata none {Quote(input)} -o {Quote(output)}";
    }

    public async Task EncodeAsync(string inputPng, string output, int quality, CancellationToken ct)
    {
        if (!IsInstalled) throw new InvalidOperationException("WebP plugin is not installed");
        var psi = new ProcessStartInfo(ExePath, BuildArgs(inputPng, output, quality))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Folder,
        };
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        p.Exited += (_, _) => exited.TrySetResult(true);
        p.Start();
        var stderr = p.StandardError.ReadToEndAsync();
        _ = p.StandardOutput.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using (timeout.Token.Register(() => exited.TrySetCanceled()))
        {
            try
            {
                await exited.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { }
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("cwebp did not finish in time");
            }
        }
        var err = (await stderr.ConfigureAwait(false)).Trim();
        if (p.ExitCode != 0 || !File.Exists(output))
            throw new IOException(string.IsNullOrEmpty(err) ? $"cwebp exited with code {p.ExitCode}" : err);
    }

    private static string Quote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
