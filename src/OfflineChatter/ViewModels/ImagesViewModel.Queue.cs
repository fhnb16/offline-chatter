using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed partial class ImagesViewModel
{
    private sealed record Generation(ImageModel Model, ImageGenParams Parameters, InputSnapshot Inputs,
        string Preview, int Interval, bool FitToVram, bool Force = false, string? Owner = null, ImageApiCall? Api = null, ImageTrial? Benchmark = null, Guid? TrialGroup = null)
    {
        public string Key { get; init; } = Guid.NewGuid().ToString("N");
    }
    private sealed record AttemptResult(string? Error, bool Retryable = false, bool Cancelled = false,
        ImageFailureReport? Failure = null);
    public sealed record QueueRow(string Id, string Title, string State, string? Error, string Action, bool CanMove);

    private readonly Random _seeds = new();
    private readonly ImageQueue<Generation> _queue = new();
    private readonly DispatcherTimer _retryTimer = new();
    private bool _pumping;

    public string PauseLabel => L.Get(_queue.Paused ? "Img_ResumeQueue" : "Img_PauseQueue");

    [RelayCommand]
    private void PauseQueue()
    {
        _queue.Paused = !_queue.Paused;
        OnPropertyChanged(nameof(PauseLabel));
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

    public string QueueTitle => L.F("Img_QueueTitle", _queue.Jobs.Count(j => !j.Finished));
    public string GenerateLabel => L.Get(_queue.Jobs.Any(j => !j.Finished) ? "Img_AddQueue" : "Img_Generate");
    public IEnumerable<QueueRow> QueueRows => _queue.Jobs.Where(j => !j.Finished).OrderByDescending(j => j == _queue.Active)
        .Concat(_queue.Jobs.Reverse().Where(j => j.Finished))
        .Select(j => new QueueRow(j.Id, j.Input.Parameters.Prompt,
            $"{Origin(j.Input)} · {L.Get("Enum_ImageJobState_" + j.State)} · {j.Attempt}/{j.MaxAttempts} · {j.Input.Model.DisplayName}",
            j.Error, L.Get(j.Finished ? "Common_Retry" : "Common_Cancel"), j.State == ImageJobState.Waiting));

    private void RefreshQueue()
    {
        OnPropertyChanged(nameof(QueueRows));
        OnPropertyChanged(nameof(QueueTitle));
        OnPropertyChanged(nameof(GenerateLabel));
    }

    private bool Enqueue(Generation input, bool retry, bool restoring = false)
    {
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

    [RelayCommand]
    private void JobAction(string id)
    {
        var job = _queue.Jobs.FirstOrDefault(j => j.Id == id);
        if (job == null) return;
        if (job.Finished)
        {
            var copy = job.Input.Api == null ? job.Input : job.Input with { Api = new ImageApiCall(job.Input.Api.Request, false) };
            if (!Enqueue(copy, job.MaxAttempts > 1)) Error = L.Get("Img_QueueFull");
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
