using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;
using OfflineChatter.Rendering;

namespace OfflineChatter.ViewModels;

public sealed partial class ImagesViewModel
{
    private sealed record Generation(ImageModel Model, ImageGenParams Parameters, InputSnapshot Inputs,
        string Preview, int Interval, bool FitToVram, bool Force = false, string? Owner = null, ImageApiCall? Api = null, ImageTrial? Benchmark = null, Guid? TrialGroup = null,
        UpscaleOptions? Upscale = null, bool UpscaleOnly = false)
    {
        public string Key { get; init; } = Guid.NewGuid().ToString("N");
    }
    private sealed record AttemptResult(string? Error, bool Retryable = false, bool Cancelled = false,
        ImageFailureReport? Failure = null, double? SecondsPerStep = null);
    public sealed record QueueRow(string Id, string Title, string State, string? Error, string Action,
        bool CanMove, bool Active, bool Finished, bool HistoryStart, string Details, QueuePreview? Preview);

    public sealed class QueuePreview : ObservableObject
    {
        private BitmapSource? _image;
        public BitmapSource? Image { get => _image; private set => SetProperty(ref _image, value); }

        public QueuePreview(BitmapSource? image) => Image = image;
        internal async Task LoadAsync(GenImage input) =>
            Image = await Task.Run(() => QueueThumbnail(input, 80));
    }

    // Repeated bindings and retries share a single thumbnail, released with the queued input.
    private readonly ConditionalWeakTable<GenImage, QueuePreview> _queuePreviews = new();
    private static BitmapSource? QueueThumbnail(GenImage image, int side)
    {
        var width = Math.Max(1, (int)((long)image.Width * side / Math.Max(side, Math.Max(image.Width, image.Height))));
        return ImagePrep.Thumbnail(image.Data, width);
    }

    private QueuePreview? PreviewFor(Generation job)
    {
        var image = job.Inputs.Init ?? job.Inputs.Refs.FirstOrDefault();
        if (image != null) return _queuePreviews.GetValue(image, input =>
        {
            var preview = new QueuePreview(null);
            _ = preview.LoadAsync(input);
            return preview;
        });
        var result = Gallery.FirstOrDefault(g => g.JobKey == job.Key)?.Thumb;
        return result == null ? null : new QueuePreview(result);
    }

    public bool KeepRepeatSeed
    {
        get => _s.Settings.Current.Images.KeepRepeatSeed;
        set
        {
            if (value == KeepRepeatSeed) return;
            _s.Settings.Current.Images.KeepRepeatSeed = value;
            OnPropertyChanged();
            _ = Task.Run(_s.Settings.Save);
        }
    }

    private readonly Random _seeds = new();

    private async Task<bool> RepeatJobAsync(ImageJob<Generation> job, bool keepSeed)
    {
        var input = job.Input;
        var request = input.Api?.Request;
        var preserve = keepSeed || input.UpscaleOnly || input.Benchmark != null ||
            request?.ContentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true;
        var p = input.Parameters.ForRepeat(preserve, _seeds);
        // JSON API requests can include several large base64 images.
        if (!preserve && request != null) request = await Task.Run(() => request.WithSeed(p.Seed));
        var copy = input with { Parameters = p, Api = request == null ? null : new ImageApiCall(request, false) };
        return Enqueue(copy, job.MaxAttempts > 1);
    }

    private readonly ImageQueue<Generation> _queue = new();
    private readonly DispatcherTimer _retryTimer = new();
    private bool _pumping;

    public bool QueuePaused => _queue.Paused;
    public int QueueCount => _queue.Jobs.Count(j => !j.Finished);
    public bool QueueEmpty => _queue.Jobs.Count == 0;
    public string PauseLabel => L.Get(_queue.Paused ? "Img_ResumeQueue" : "Img_PauseQueue");

    [RelayCommand]
    private void PauseQueue()
    {
        _queue.Paused = !_queue.Paused;
        OnPropertyChanged(nameof(PauseLabel));
        OnPropertyChanged(nameof(QueuePaused));
        if (_queue.Paused) _retryTimer.Stop();
        else _ = PumpAsync();
        RefreshQueue();
    }

    [RelayCommand]
    private void MoveNext(string id)
    {
        if (_queue.MoveNext(id)) RefreshQueue();
    }

    private static string Origin(Generation job) => job.Benchmark != null ? TrialName(job.Benchmark) : job.Api != null ? "API" : L.Get(job.Owner != null ? "Img_OriginWeb" : "Img_OriginPc");

    private static string JobTitle(Generation job) =>
        string.IsNullOrWhiteSpace(job.Parameters.Prompt) || job.Parameters.Prompt == job.Api?.Request.Route
            ? L.Get("ImgWeb_JobTitle") : job.Parameters.Prompt;

    public string QueueTitle => L.F("Img_QueueTitle", _queue.Jobs.Count(j => !j.Finished));
    public string GenerateLabel => L.Get(_queue.Jobs.Any(j => !j.Finished) ? "Img_AddQueue" : "Img_Generate");
    public IEnumerable<QueueRow> QueueRows
    {
        get
        {
            bool history = false;
            foreach (var job in _queue.Jobs.Where(j => !j.Finished).Concat(_queue.Jobs.Reverse().Where(j => j.Finished)))
            {
                var title = JobTitle(job.Input);
                var state = L.Get("Enum_ImageJobState_" + job.State) + " · " + Origin(job.Input);
                var details = $"{title}\n{job.Input.Model.DisplayName} · {job.Attempt}/{job.MaxAttempts}";
                if (job.Error != null) details += "\n" + job.Error;
                var active = job.State == ImageJobState.Running;
                var action = L.Get(job.Finished ? "Common_Retry" : active ? "Img_StopActive" : "Common_Cancel");
                yield return new QueueRow(job.Id, title.Replace('\r', ' ').Replace('\n', ' ').Trim(), state, job.Error,
                    action, job.State == ImageJobState.Waiting, active, job.Finished, job.Finished && !history, details, PreviewFor(job.Input));
                history |= job.Finished;
            }
        }
    }

    private void RefreshQueue()
    {
        OnPropertyChanged(nameof(QueueRows));
        OnPropertyChanged(nameof(QueueCount));
        OnPropertyChanged(nameof(UpscaleAction));
        OnPropertyChanged(nameof(QueueEmpty));
        OnPropertyChanged(nameof(QueueTitle));
        OnPropertyChanged(nameof(GenerateLabel));
    }

    private bool Enqueue(Generation input, bool retry, bool restoring = false)
    {
        if (input.Upscale != null && RemoveUpscalerCommand.IsRunning) return false;
        if (!restoring) input = input with { Key = Guid.NewGuid().ToString("N") };
        var s = input.Inputs;
        var bytes = (input.Api?.Request.Body.LongLength ?? 0) + s.Refs.Sum(r => r.Data.LongLength) + (s.Init?.Data.LongLength ?? 0) + (s.Mask?.LongLength ?? 0);
        if (_closingQueue || IsReleasingMemory || _queue.Add(input, retry, bytes) is not { } job) return false;
        Track(job);
        RefreshQueue();
        _ = PumpAsync();
        return true;
    }

    private async Task PumpAsync()
    {
        if (_pumping) return;
        _pumping = true;
        _retryTimer.Stop();
        try
        {
            while (!_closingQueue && _queue.StartNext(DateTime.UtcNow) is { } job)
            {
                RefreshQueue();
                using var cts = _cts = new CancellationTokenSource();
                AttemptResult outcome;
                try
                {
                    if (_saving.TryGetValue(job.Input.Key, out var saved)) await saved;
                    outcome = cts.IsCancellationRequested ? new(null, Cancelled: true)
                        : job.Input.UpscaleOnly ? await RunUpscaleAsync(job.Input, job.Input.Parameters, null, cts)
                        : job.Input.Benchmark == null ? await RunGenerationAsync(job.Input, cts)
                        : await RunTrialAsync(job.Input, cts);
                }
                catch (Exception ex)
                {
                    Error = L.F("Img_Failed", ex.GetBaseException().Message);
                    outcome = new(Error, Cancelled: cts.IsCancellationRequested);
                    IsGenerating = _s.ImageBusy = false;
                }
                _cts = null;
                var retry = outcome.Retryable || ImageMemoryPolicy.CanRetryEncoder(outcome.Failure, job.Attempt,
                    _s.ImageServer.State == ServerState.Stopped);
                // Stop can arrive while awaiting process cleanup, after an error was already caught.
                var cancelled = outcome.Cancelled || (outcome.Error != null && cts.IsCancellationRequested);
                _queue.Finish(DateTime.UtcNow, outcome.Error, retry, cancelled);
                job.Input.Api?.Finish(outcome.Error, cancelled);
                if (job.Finished && !_closingQueue && !_s.ShuttingDown) _ = ForgetAsync(job.Input.Key);
                TrimApiResults();
                RefreshQueue();
            }
            if (!_queue.Paused && _queue.Jobs.Min(j => j.RetryAt) is { } next)
            {
                _retryTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, (next - DateTime.UtcNow).TotalMilliseconds));
                _retryTimer.Start();
            }
        }
        finally { _pumping = false; }
    }

    private void CancelPendingJobs()
    {
        _retryTimer.Stop();
        foreach (var job in _queue.Jobs.ToArray())
            if (_queue.CancelPending(job.Id))
            {
                job.Input.Api?.Finish(null, true);
                _ = ForgetAsync(job.Input.Key);
            }
        RefreshQueue();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task JobActionAsync(string id)
    {
        var job = _queue.Jobs.FirstOrDefault(j => j.Id == id);
        if (job == null) return;
        if (job.Finished)
        {
            try
            {
                if (!await RepeatJobAsync(job, KeepRepeatSeed)) Error = L.Get("Img_QueueFull");
            }
            catch (Newtonsoft.Json.JsonException) { Error = L.Get("ImgWeb_Invalid"); }
        }
        else CancelJob(id);
    }

    private bool CancelJob(string id)
    {
        if (_queue.Active?.Id == id) { Cancel(); return true; }
        var pending = _queue.Jobs.FirstOrDefault(j => j.Id == id);
        if (!_queue.CancelPending(id)) return false;
        pending?.Input.Api?.Finish(null, true);
        if (pending != null) _ = ForgetAsync(pending.Input.Key);
        RefreshQueue();
        return true;
    }
}
