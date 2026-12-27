using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;
using OfflineChatter.Rendering;

namespace OfflineChatter.ViewModels;

public enum ImageWorkspace { Generate, Upscale }

public sealed partial class ImagesViewModel
{
    private static readonly ImageModel Upscaler = new() { Id = "realesrgan", DisplayName = "Real-ESRGAN" };
    private EsrganPlugin Esrgan => new(_s.Paths.Plugins);
    public ImageWorkspace[] Workspaces { get; } = { ImageWorkspace.Generate, ImageWorkspace.Upscale };

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsUpscale), nameof(IsSetupNeeded), nameof(HasDroppedParams))]
    private ImageWorkspace _workspace;
    public bool IsUpscale => Workspace == ImageWorkspace.Upscale;
    [ObservableProperty] private bool _autoUpscale;
    [ObservableProperty] private bool _upscaleReady;
    [ObservableProperty] private string? _installMessage;
    [ObservableProperty] private bool _installingUpscaler;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UpscaleSummary))]
    private RefImageItem? _upscaleImage;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UpscaleSummary))]
    private int _upscaleScale = 2;
    [ObservableProperty] private bool _illustration;
    public int[] UpscaleScales { get; } = { 2, 4 };
    private int FinalScale => AutoUpscale ? UpscaleScale : 1;
    partial void OnAutoUpscaleChanged(bool value) => UpdateVramFit();
    partial void OnUpscaleScaleChanged(int value)
    {
        OnPropertyChanged(nameof(AutoUpscaleSummary));
        OnPropertyChanged(nameof(QueueUpscaleLabel));
        UpdateVramFit();
    }

    public string AutoUpscaleSummary => $"{Width} × {Height} → {(long)Width * UpscaleScale} × {(long)Height * UpscaleScale}";
    private UpscaleOptions SelectedUpscale => new(UpscaleScale, Illustration);
    public string? UpscaleSummary => UpscaleImage?.Image is { } img
        ? $"{img.Width} × {img.Height} → {img.Width * UpscaleScale} × {img.Height * UpscaleScale}" : null;

    public bool SupportsUpscaler => Environment.Is64BitOperatingSystem;
    internal async Task CheckUpscalerAsync()
    {
        if (RemoveUpscalerCommand.IsRunning) return;
        UpscaleReady = await Task.Run(() => Esrgan.IsInstalled);
    }

    [RelayCommand]
    private async Task RemoveUpscalerAsync()
    {
        if (_queue.Jobs.Any(j => !j.Finished && j.Input.Upscale != null))
        {
            InstallMessage = L.Get("Plugin_EsrganBusy");
            return;
        }
        UpscaleReady = false;
        AutoUpscale = false;
        InstallMessage = null;
        try { await Task.Run(Esrgan.Remove); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            InstallMessage = L.F("Data_Failed", ex.Message);
            UpscaleReady = await Task.Run(() => Esrgan.IsInstalled);
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task InstallUpscalerAsync(CancellationToken ct)
    {
        if (!SupportsUpscaler || RemoveUpscalerCommand.IsRunning) return;
        InstallingUpscaler = true;
        InstallMessage = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            var progress = new Progress<int>(n => { if (InstallingUpscaler) InstallMessage = $"Real-ESRGAN · {n}%"; });
            await Task.Run(() => Esrgan.InstallAsync(_s.Http, progress, timeout.Token), timeout.Token);
            await CheckUpscalerAsync();
            InstallMessage = null;
        }
        catch (Exception ex)
        {
            InstallMessage = ct.IsCancellationRequested ? L.Get("Img_Canceled") : L.F("Img_Failed", ex.GetBaseException().Message);
        }
        finally { InstallingUpscaler = false; }
    }

    [RelayCommand]
    private void PickUpscale()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = L.Get("Img_PickInit"), Filter = L.Get("Img_ImageFilter") + ImageFilterExt };
        if (dialog.ShowDialog() == true) _ = LoadUpscaleAsync(dialog.FileName);
    }

    [RelayCommand]
    private async Task UpscaleSelectedAsync(GalleryItem? item)
    {
        if (item == null) return;
        Workspace = ImageWorkspace.Upscale;
        await LoadUpscaleAsync(item.Path, item.SourceImageName);
    }

    private int _upscaleLoad;
    private async Task LoadUpscaleAsync(string? path, string? sourceName = null)
    {
        if (string.IsNullOrEmpty(path)) return;
        var version = ++_upscaleLoad;
        UpscaleImage = null;
        Error = null;
        try
        {
            var item = await Task.Run(() => RefImageItem.Create(ImagePrep.FromFile(path!), Path.GetFileName(path), sourceName));
            if (version == _upscaleLoad) UpscaleImage = item;
        }
        catch (Exception ex)
        {
            if (version == _upscaleLoad) Error = L.F("Img_CannotOpen", Path.GetFileName(path), ex.GetBaseException().Message);
        }
    }

    private bool CheckUpscale(UpscaleOptions options, int w, int h)
    {
        if (!UpscaleReady) Error = L.Get("Img_UpscaleMissing");
        else if (!options.CanProcess(w, h)) Error = L.Get("Img_UpscaleSize");
        else return true;
        return false;
    }

    private static Generation UpscaleJob(GenImage image, UpscaleOptions options, string? sourceName, string? owner)
    {
        var p = new ImageGenParams
        {
            Width = image.Width, Height = image.Height, Seed = -1, ModelName = Upscaler.DisplayName,
            Prompt = L.F("Img_UpscaleTitle", options.Scale)
        };
        var inputs = new InputSnapshot(Array.Empty<GenImage>(), sourceName, image, null, false, 0, 1, false, 512);
        return new Generation(Upscaler, p, inputs, "none", 1, false, Owner: owner, Upscale: options, UpscaleOnly: true);
    }

    internal async Task<string?> EnqueueFileUpscaleAsync(GalleryItem item)
    {
        var options = SelectedUpscale;
        try
        {
            var image = await Task.Run(() => ImagePrep.FromFile(item.Path));
            if (!UpscaleReady) return L.Get("Img_UpscaleMissing");
            if (!options.CanProcess(image.Width, image.Height)) return L.Get("Img_UpscaleSize");
            return Enqueue(UpscaleJob(image, options, item.SourceImageName, null), false) ? null : L.Get("Img_QueueFull");
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        { return L.F("Img_CannotOpen", Path.GetFileName(item.Path), ex.Message); }
    }

    public string QueueUpscaleLabel => L.F("Img_QueueUpscale", UpscaleScale);
    public string UpscaleAction => IsGenerating || QueueCount > 0 ? L.Get("Img_AddQueue") : L.Get("Img_Upscale");

    [RelayCommand]
    private async Task QueueSelectedUpscaleAsync(GalleryItem? item)
    {
        if (item == null) return;
        if (!UpscaleReady) { await UpscaleSelectedAsync(item); return; }
        Error = await EnqueueFileUpscaleAsync(item);
    }

    [RelayCommand]
    private void QueueUpscale()
    {
        if (UpscaleImage is not { } item) { Error = L.Get("Img_UpscaleDrop"); return; }
        var options = SelectedUpscale;
        if (!CheckUpscale(options, item.Image.Width, item.Image.Height)) return;
        Error = null;
        if (!Enqueue(UpscaleJob(item.Image, options, item.SourceImageName, null), false)) Error = L.Get("Img_QueueFull");
    }

    private void PublishResults(List<GalleryItem> saved, BitmapSource? before, string key)
    {
        foreach (var item in saved)
        {
            item.JobKey = key;
            item.Before = before;
            Gallery.Insert(0, item);
        }
        // A new render must not evict the image being viewed at the page boundary.
        while (Gallery.Count > _galleryLimit && Gallery[Gallery.Count - 1].OpenViewers == 0)
        {
            HasEarlier = true;
            Gallery.RemoveAt(Gallery.Count - 1);
        }
        _cursor = Gallery.LastOrDefault()?.WebId;
        OnPropertyChanged(nameof(HasGallery));
        SelectedImage = saved.FirstOrDefault();
        IsComparing = before != null;
    }

    private async Task<AttemptResult> RunUpscaleAsync(Generation job, ImageGenParams parameters,
        IReadOnlyList<byte[]>? generated, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var options = job.Upscale!;
        var images = generated ?? new[] { job.Inputs.Init!.Data };
        var watch = Stopwatch.StartNew();
        IsGenerating = _s.ImageBusy = true;
        _nativeProgress = true;
        _livePreviewOn = false;
        LivePreview = null;
        CanForceRun = false;
        _blockedJob = null;
        Error = LastStats = ConditioningText = SlowHint = ProgressText = null;
        Status = L.F("Img_UpscaleTitle", options.Scale);
        ProgressIndeterminate = true;
        ProgressValue = 0;
        _startedAt = DateTime.Now;
        _clock.Start();
        try
        {
            if (!await Task.Run(() => Esrgan.IsInstalled, ct))
            {
                UpscaleReady = false;
                AutoUpscale = false;
                throw new FileNotFoundException();
            }
            for (var i = 0; i < images.Count; i++)
            {
                var index = i;
                var progress = new Progress<int>(n =>
                {
                    if (_cts != cts || ct.IsCancellationRequested) return;
                    ProgressIndeterminate = false;
                    ProgressValue = (index * 100 + n) / images.Count;
                    ProgressText = $"{Status} · {ProgressValue}%";
                });
                var protectedId = job.UpscaleOnly && _saving.ContainsKey(job.Key) ? job.Key : null;
                var (items, before) = await Task.Run(async () =>
                {
                    var src = job.UpscaleOnly ? job.Inputs.Init! : ImagePrep.FromBytes(images[index]);
                    if (!options.CanProcess(src.Width, src.Height)) throw new ArgumentOutOfRangeException();
                    var png = PngMeta.IsPng(src.Data) && (!job.UpscaleOnly || job.Owner == null) ? src.Data
                        : ImagePrep.EncodePng(ImagePrep.Decode(src.Data) ?? throw new InvalidDataException());
                    var output = await Esrgan.RunAsync(png, options, progress, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    var p = parameters.Clone();
                    p.Width = src.Width * options.Scale;
                    p.Height = src.Height * options.Scale;
                    p.SizeFromRef = false;
                    p.LongSide = null;
                    p.BatchCount = 1;
                    if (options.NativeScale != options.Scale)
                        output = ImagePrep.EncodePng(ImagePrep.Thumbnail(output, p.Width) ?? throw new InvalidDataException());
                    ct.ThrowIfCancellationRequested();
                    var result = new ImageResult(new[] { output }, options.Model, watch.Elapsed, p.Seed);
                    var saved = Save(result, p, job.Model, new ImageRequest(), job.Inputs.SourceImageName, protectedId);
                    return (saved, QueueThumbnail(src, 768));
                }, ct);
                PublishResults(items, before, job.Key);
            }
            Status = null;
            LastStats = $"Real-ESRGAN · {SelectedImage?.Params?.Width} × {SelectedImage?.Params?.Height} · {watch.Elapsed:mm\\:ss}";
            return new(null);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                Status = L.Get("Img_Canceled");
                return new(null, Cancelled: true);
            }
            Status = null;
            Error = ex is FileNotFoundException ? L.Get("Img_UpscaleMissing")
                : ex is ArgumentOutOfRangeException ? L.Get("Img_UpscaleSize")
                : L.F("Img_UpscaleError", ex.GetBaseException().Message);
            return new(Error);
        }
        finally
        {
            if (job.UpscaleOnly)
            {
                _clock.Stop();
                IsGenerating = _s.ImageBusy = ProgressIndeterminate = false;
                ProgressValue = 0;
                ElapsedText = ProgressText = null;
            }
        }
    }
}
