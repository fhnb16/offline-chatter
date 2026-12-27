using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Net;

namespace OfflineChatter.Core.Images;

/// <summary>Optional standalone Real-ESRGAN NCNN Vulkan, independent of sd-server.</summary>
public sealed class EsrganPlugin
{
    public const string Url = "https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.5.0/realesrgan-ncnn-vulkan-20220424-windows.zip";
    public const string Sha256 = "ABC02804E17982A3BE33675E4D471E91EA374E65B70167ABC09E31ACB412802D";
    private const int ArchiveBytes = 45474481;
    private const string Exe = "realesrgan-ncnn-vulkan.exe";
    private static readonly string[] Files =
    {
        Exe, "vcomp140.dll",
        "models/realesrgan-x4plus.param", "models/realesrgan-x4plus.bin",
        "models/realesr-animevideov3-x2.param", "models/realesr-animevideov3-x2.bin",
        "models/realesr-animevideov3-x4.param", "models/realesr-animevideov3-x4.bin"
    };

    private readonly string _folder;
    public EsrganPlugin(string plugins) => _folder = Path.Combine(plugins, "realesrgan-20220424");
    public bool IsInstalled => Files.All(f => File.Exists(Path.Combine(_folder, f)));

    // Leave unrelated files and any in-flight images alone.
    public void Remove()
    {
        foreach (var name in Files)
        {
            var file = Path.Combine(_folder, name);
            if (File.Exists(file)) File.Delete(file);
        }
    }

    public async Task InstallAsync(HttpService http, IProgress<int> progress, CancellationToken ct)
    {
        if (!Environment.Is64BitOperatingSystem) throw new PlatformNotSupportedException("Windows x64");
        Directory.CreateDirectory(_folder);
        var zip = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var response = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Url),
                HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var src = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using (var dst = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            using (ct.Register(src.Dispose))
            {
                var buffer = new byte[81920];
                int read, previous = -1;
                while ((read = await src.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                {
                    if (dst.Length + read > ArchiveBytes) throw new InvalidDataException("Real-ESRGAN ZIP");
                    await dst.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                    var percent = (int)(dst.Position * 100 / ArchiveBytes);
                    if (percent != previous) progress.Report(previous = percent);
                }
            }
            InstallArchive(zip, ct);
        }
        finally { File.Delete(zip); }
    }

    internal void InstallArchive(string zip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!WebpPlugin.HashMatches(zip, Sha256)) throw new InvalidDataException("Real-ESRGAN SHA-256");
        using var archive = ZipFile.OpenRead(zip);
        Directory.CreateDirectory(Path.Combine(_folder, "models"));
        foreach (var name in Enumerable.Reverse(Files))
        {
            ct.ThrowIfCancellationRequested();
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException(name);
            var path = Path.Combine(_folder, name);
            var tmp = path + ".tmp";
            try
            {
                entry.ExtractToFile(tmp, true);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally { File.Delete(tmp); }
        }
    }

    public async Task<byte[]> RunAsync(byte[] png, UpscaleOptions options, IProgress<int> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsInstalled) throw new FileNotFoundException(Exe);
        if (!PngMeta.IsPng(png) || PngMeta.ReadSize(png) is not { } size || !options.CanProcess(size.width, size.height))
            throw new ArgumentException(nameof(png));
        var id = Guid.NewGuid().ToString("N");
        var input = Path.Combine(_folder, id + "-in.png");
        var output = Path.Combine(_folder, id + "-out.png");
        try
        {
            using (var stream = new FileStream(input, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await stream.WriteAsync(png, 0, png.Length, ct).ConfigureAwait(false);
            using var job = new ProcessJob(logSource: "ESRGAN");
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(Path.Combine(_folder, Exe),
                    $"-i {id}-in.png -o {id}-out.png -n {options.Model} -s {options.NativeScale} -t 128 -j 1:1:1")
                {
                    WorkingDirectory = _folder, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true
                },
                EnableRaisingEvents = true
            };
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (_, _) => exited.TrySetResult(true);
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is { } line && line.EndsWith("%", StringComparison.Ordinal) &&
                    double.TryParse(line.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                    value is >= 0 and <= 100) progress.Report((int)value);
            };
            ct.ThrowIfCancellationRequested();
            process.Start();
            job.Attach(process);
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            using (timeout.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { exited.TrySetCanceled(); }
            }))
                await exited.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested) throw new TimeoutException("Real-ESRGAN");
            if (process.ExitCode != 0 || !File.Exists(output)) throw new IOException($"Real-ESRGAN ({process.ExitCode})");
            var data = File.ReadAllBytes(output);
            if (!PngMeta.IsPng(data) || PngMeta.ReadSize(data) is not { } result ||
                result.width != size.width * options.NativeScale || result.height != size.height * options.NativeScale)
                throw new InvalidDataException("Real-ESRGAN PNG");
            return data;
        }
        finally
        {
            File.Delete(input);
            File.Delete(output);
        }
    }
}
