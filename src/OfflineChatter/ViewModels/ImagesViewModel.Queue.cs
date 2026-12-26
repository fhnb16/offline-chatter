using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed partial class ImagesViewModel
{
    private sealed record Generation(ImageModel Model, ImageGenParams Parameters, InputSnapshot Inputs,
        string Preview, int Interval, bool FitToVram, bool Force = false);
    private sealed record AttemptResult(string? Error, bool Retryable = false, bool Cancelled = false);
    public sealed record QueueRow(string Id, string Title, string State, string? Error, string Action);

    private readonly Random _seeds = new();
    private readonly ImageQueue<Generation> _queue = new();
    private readonly DispatcherTimer _retryTimer = new();
    private bool _pumping;

    public string QueueTitle => L.F("Img_QueueTitle", _queue.Jobs.Count(j => !j.Finished));
    public string GenerateLabel => L.Get(_queue.Jobs.Any(j => !j.Finished) ? "Img_AddQueue" : "Img_Generate");
    public IEnumerable<QueueRow> QueueRows => _queue.Jobs.Where(j => !j.Finished)
        .Concat(_queue.Jobs.Reverse().Where(j => j.Finished))
        .Select(j => new QueueRow(j.Id, j.Input.Parameters.Prompt,
            $"{L.Get("Enum_ImageJobState_" + j.State)} · {j.Attempt}/{j.MaxAttempts} · {j.Input.Model.DisplayName}",
            j.Error, L.Get(j.Finished ? "Common_Retry" : "Common_Cancel")));

    private void RefreshQueue()
    {
        OnPropertyChanged(nameof(QueueRows));
        OnPropertyChanged(nameof(QueueTitle));
        OnPropertyChanged(nameof(GenerateLabel));
    }

    private bool Enqueue(Generation input, bool retry)
    {
        var s = input.Inputs;
        var bytes = s.Refs.Sum(r => r.Data.LongLength) + (s.Init?.Data.LongLength ?? 0) + (s.Mask?.LongLength ?? 0);
        if (IsReleasingMemory || _queue.Add(input, retry, bytes) == null) return false;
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
            while (_queue.StartNext(DateTime.UtcNow) is { } job)
            {
                RefreshQueue();
                using var cts = _cts = new CancellationTokenSource();
                AttemptResult outcome;
                try { outcome = await RunGenerationAsync(job.Input, cts); }
                catch (Exception ex)
                {
                    Error = L.F("Img_Failed", ex.GetBaseException().Message);
                    outcome = new(Error, Cancelled: cts.IsCancellationRequested);
                    IsGenerating = _s.ImageBusy = false;
                }
                _cts = null;
                _queue.Finish(DateTime.UtcNow, outcome.Error, outcome.Retryable, outcome.Cancelled);
                RefreshQueue();
            }
            if (_queue.Jobs.Min(j => j.RetryAt) is { } next)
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
        foreach (var job in _queue.Jobs.ToArray()) _queue.CancelPending(job.Id);
        RefreshQueue();
    }

    [RelayCommand]
    private void JobAction(string id)
    {
        var job = _queue.Jobs.FirstOrDefault(j => j.Id == id);
        if (job == null) return;
        if (job.Finished)
        {
            if (!Enqueue(job.Input, job.MaxAttempts > 1)) Error = L.Get("Img_QueueFull");
        }
        else CancelJob(id);
    }

    private bool CancelJob(string id)
    {
        if (_queue.Active?.Id == id) { Cancel(); return true; }
        if (!_queue.CancelPending(id)) return false;
        RefreshQueue();
        return true;
    }
}
