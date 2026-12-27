using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Chat;
using OfflineChatter.Localization;
using OfflineChatter.Rendering;

namespace OfflineChatter.ViewModels;

public sealed partial class ImagePreviewViewModel : ObservableObject, IDisposable
{
    private readonly ChatAttachment? _attachment;
    private readonly ImagesViewModel? _images;
    private GalleryItem? _current;
    private bool _disposed;
    private bool _loading;
    public bool IsGallery => _images != null;
    public string Name => _current != null ? Path.GetFileName(_current.Path) : _attachment?.Name ?? "";
    public string Size => Image is { } img ? $"{img.PixelWidth} × {img.PixelHeight}" : "";
    public string Position => _images == null || _current == null ? "" :
        $"{_images.Gallery.IndexOf(_current) + 1} / {_images.Gallery.Count}" + (_images.HasEarlier ? "+" : "");
    public string? UpscaleLabel => _images?.QueueUpscaleLabel;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Size))]
    private BitmapSource? _image;
    [ObservableProperty] private string? _status;

    public ImagePreviewViewModel(ChatAttachment attachment) => _attachment = attachment;

    public ImagePreviewViewModel(ImagesViewModel images, GalleryItem item)
    {
        _images = images;
        _current = item;
        item.OpenViewers++;
        images.Gallery.CollectionChanged += GalleryChanged;
        images.PropertyChanged += ImagesChanged;
    }

    private void GalleryChanged(object sender, NotifyCollectionChangedEventArgs e) => RefreshNavigation();
    private void ImagesChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImagesViewModel.HasEarlier)) RefreshNavigation();
        if (e.PropertyName == nameof(ImagesViewModel.QueueUpscaleLabel)) OnPropertyChanged(nameof(UpscaleLabel));
    }

    private void RefreshNavigation()
    {
        OnPropertyChanged(nameof(Position));
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_current != null) _current.OpenViewers--;
        if (_images == null) return;
        _images.Gallery.CollectionChanged -= GalleryChanged;
        _images.PropertyChanged -= ImagesChanged;
    }

    public Task LoadAsync() => NavigateAsync(0);

    private bool CanPrevious() => !_loading && _images != null && _current != null && _images.Gallery.IndexOf(_current) > 0;
    private bool CanNext() => !_loading && _images != null && _current != null &&
        (_images.HasEarlier || _images.Gallery.IndexOf(_current) + 1 < _images.Gallery.Count);

    [RelayCommand(CanExecute = nameof(CanPrevious))]
    private Task PreviousAsync() => NavigateAsync(-1);

    [RelayCommand(CanExecute = nameof(CanNext))]
    private Task NextAsync() => NavigateAsync(1);

    private async Task NavigateAsync(int delta)
    {
        if (_loading || _disposed) return;
        _loading = true;
        RefreshNavigation();
        Status = L.Get("ImgWeb_ImageLoading");
        try
        {
            if (_images != null && _current != null && delta != 0)
            {
                var items = _images.Gallery;
                var index = items.IndexOf(_current);
                if (delta > 0 && index + 1 >= items.Count && _images.HasEarlier)
                {
                    await _images.LoadGalleryAsync();
                    if (_disposed) return;
                    index = items.IndexOf(_current);
                }
                var target = index + delta;
                if (target < 0 || target >= items.Count)
                {
                    Status = _images.Error;
                    return;
                }
                _current.OpenViewers--;
                _current = items[target];
                _current.OpenViewers++;
                OnPropertyChanged(nameof(Name));
            }
            Image = null;
            var item = _current;
            var bitmap = await Task.Run(() => item == null
                ? ImagePrep.Decode(Convert.FromBase64String(_attachment!.Data))
                : ImagesViewModel.LoadThumb(item.Path, 0));
            if (_disposed) return;
            Image = bitmap;
            Status = bitmap == null ? L.Get("ImgWeb_ImageFailed") : null;
        }
        catch (Exception ex) when (ex is FormatException or IOException or ArgumentException or OutOfMemoryException)
        { Status = L.F("Data_Failed", ex.Message); }
        finally
        {
            _loading = false;
            RefreshNavigation();
        }
    }

    internal ProcessStartInfo? DefaultViewerRequest => _current == null ? null :
        new ProcessStartInfo(_current.Path) { UseShellExecute = true };

    [RelayCommand]
    private async Task OpenDefaultAsync()
    {
        if (DefaultViewerRequest is not { } request) return;
        var path = request.FileName;
        try
        {
            await Task.Run(() =>
            {
                if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
                    throw new FileNotFoundException(L.Get("ImgWeb_Gone"));
                using var process = Process.Start(request);
            });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        { Status = L.F("Data_Failed", ex.Message); }
    }

    [RelayCommand]
    private async Task UpscaleAsync()
    {
        if (_images == null || _current == null) return;
        var item = _current;
        var error = await _images.EnqueueFileUpscaleAsync(item);
        if (item == _current) Status = error ?? L.Get("ImgWeb_Added");
    }

    [RelayCommand]
    private async Task CopyAsync()
    {
        if (Image is not { } img) return;
        try
        {
            var bytes = await Task.Run(() => ImagePrep.EncodePng(img));
            if (_disposed || Image != img) return;
            var data = new DataObject();
            data.SetImage(img);
            using var png = new MemoryStream(bytes);
            data.SetData("PNG", png);
            Clipboard.SetDataObject(data, copy: true);
            Status = L.Get("Preview_Copied");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException or InvalidOperationException or NotSupportedException)
        { Status = L.F("Data_Failed", ex.Message); }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (_images != null && _current != null)
        {
            await _images.SaveImageAsCommand.ExecuteAsync(_current);
            return;
        }
        if (_attachment == null) return;
        var (format, ext) = _attachment.MimeType.ToLowerInvariant() switch
        {
            "image/png" => ("PNG", ".png"),
            "image/bmp" => ("BMP", ".bmp"),
            "image/gif" => ("GIF", ".gif"),
            "image/tiff" => ("TIFF", ".tif"),
            "image/webp" => ("WebP", ".webp"),
            _ => ("JPEG", ".jpg"),
        };
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = Path.GetFileNameWithoutExtension(_attachment.Name) + ext,
            Filter = format + "|*" + ext + "|*.*|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var path = dlg.FileName;
            await Task.Run(() => File.WriteAllBytes(path, Convert.FromBase64String(_attachment.Data)));
            Status = L.F("Preview_Saved", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        { Status = L.F("Data_Failed", ex.Message); }
    }
}
