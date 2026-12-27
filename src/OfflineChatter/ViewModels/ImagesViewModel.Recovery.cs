using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;
using OfflineChatter.Rendering;

namespace OfflineChatter.ViewModels;

public sealed partial class ImagesViewModel
{
    private sealed record PendingHeader(string ModelId, string Family, string Name, ImageGenParams Parameters, bool Retry,
        string Preview, int Interval, bool Fit, int References, bool Init, bool Mask, string? SourceName,
        bool Limit, int RefLimit, int Multiple, bool AutoTiling, int TileSize, string? Owner, string? Route, string? ContentType,
        UpscaleOptions? Upscale = null, bool UpscaleOnly = false);

    public sealed record PendingRow(string Id, string Title, string Detail, bool CanResume);
    public ObservableCollection<PendingRow> Interrupted { get; } = new();
    public string InterruptedTitle => L.F("Img_Interrupted", Interrupted.Count);
    public int[] RetentionChoices { get; } = { 1, 3, 7, 14, 30 };
    [ObservableProperty] private bool _savePending;
    [ObservableProperty] private int _retentionDays;
    [ObservableProperty] private string? _recoveryMessage;
    private readonly Dictionary<string, PendingHeader> _interruptedHeaders = new();
    private readonly Dictionary<string, Task> _saving = new();
    private readonly SemaphoreSlim _snapshotWriter = new(1, 1);
    private ImageRecoveryStore Recovery => new(_s.Paths);

    partial void OnSavePendingChanged(bool value)
    {
        _s.Settings.Current.Images.SavePendingJobs = value;
        _ = Task.Run(_s.Settings.Save);
        foreach (var job in _queue.Jobs.Where(j => !j.Finished))
            if (value) Track(job);
            else _ = ForgetAsync(job.Input.Key);
    }

    partial void OnRetentionDaysChanged(int value)
    {
        _s.Settings.Current.Images.PendingDays = value;
        _ = Task.Run(_s.Settings.Save);
    }

    private async Task LoadInterruptedAsync()
    {
        try
        {
            var days = RetentionDays;
            var rows = await Task.Run(() => Recovery.List<PendingHeader>(days, CancellationToken.None));
            foreach (var row in rows)
            {
                if (_queue.Jobs.Any(j => j.Input.Key == row.Id)) continue;
                var h = row.Header;
                if (h != null) _interruptedHeaders[row.Id] = h;
                var note = h == null ? L.Get("Img_LockedJob") : row.HasOutput ? L.Get("Img_OutputExists") : h.Name;
                Interrupted.Add(new(row.Id, h?.Parameters.Prompt ?? "—", row.CreatedUtc.ToLocalTime().ToString("g") + " · " + note, h != null && !row.HasOutput));
            }
            OnPropertyChanged(nameof(InterruptedTitle));
        }
        catch (Exception ex) { RecoveryMessage = ex.GetBaseException().Message; }
    }

    private bool _closingQueue;
    internal async Task PrepareQueueForExitAsync()
    {
        _closingQueue = true;
        _retryTimer.Stop();
        await Task.WhenAll(_saving.Values.ToArray());
    }

    private void Track(ImageJob<Generation> job)
    {
        if (!SavePending || _saving.ContainsKey(job.Input.Key) || job.Input.Benchmark != null) return;
        _saving[job.Input.Key] = SavePendingAsync(job);
    }

    private async Task SavePendingAsync(ImageJob<Generation> job)
    {
        var g = job.Input;
        var s = g.Inputs;
        var h = new PendingHeader(g.Model.Id, g.Model.Family, g.Model.DisplayName, g.Parameters, job.MaxAttempts > 1,
            g.Preview, g.Interval, g.FitToVram, s.Refs.Count, s.Init != null, s.Mask != null, s.SourceImageName,
            s.LimitSize, s.RefLimit, s.Multiple, s.AutoTiling, s.TileSize, g.Owner, g.Api?.Request.Route, g.Api?.Request.ContentType, g.Upscale, g.UpscaleOnly);
        var attachments = s.Refs.Select(r => r.Data).ToList();
        if (s.Init != null) attachments.Add(s.Init.Data);
        if (s.Mask != null) attachments.Add(s.Mask);
        if (g.Api != null) attachments.Add(g.Api.Request.Body);
        try
        {
            await Task.Run(async () =>
            {
                await _snapshotWriter.WaitAsync().ConfigureAwait(false);
                try { Recovery.Save(g.Key, h, attachments, CancellationToken.None); }
                finally { _snapshotWriter.Release(); }
            });
        }
        catch (Exception ex) { RecoveryMessage = L.F("Img_RecoveryFailed", ex.GetBaseException().Message); }
    }

    private async Task ForgetAsync(string id)
    {
        if (!_saving.TryGetValue(id, out var saved)) return;
        _saving.Remove(id);
        try
        {
            await saved;
            await Task.Run(() => Recovery.Remove(id));
        }
        catch (Exception ex) { RecoveryMessage = ex.GetBaseException().Message; }
    }

    [RelayCommand]
    private async Task ResumeInterruptedAsync(PendingRow row)
    {
        if (!_interruptedHeaders.TryGetValue(row.Id, out var h) || !row.CanResume) return;
        RecoveryMessage = null;
        var model = h.UpscaleOnly ? Upscaler : _s.ImageModels.Find(h.ModelId);
        if (model == null || model.Family != h.Family || (!h.UpscaleOnly && !await Task.Run(() => model.IsReady)))
        { RecoveryMessage = L.Get("Img_NoModel"); return; }
        try
        {
            var generation = await Task.Run(() =>
            {
                if (!ImageRecoveryStore.HasSpace(_s.ImagesFolder, (long)h.Parameters.Width * h.Parameters.Height * 5 * Math.Max(1, h.Parameters.BatchCount)))
                    throw new IOException(L.Get("Img_DiskFull"));
                var store = Recovery;
                if (store.HasOutput(row.Id)) throw new IOException(L.Get("Img_OutputExists"));
                var files = store.ReadAttachments(row.Id, CancellationToken.None);
                var i = h.References;
                var refs = files.Take(i).Select(ImagePrep.FromBytes).ToArray();
                var init = h.Init ? ImagePrep.FromBytes(files[i++]) : null;
                var mask = h.Mask ? files[i++] : null;
                var api = h.Route == null ? null : new ImageApiCall(new ImageApiRequest(h.Route, h.ContentType!, files[i]), false);
                var inputs = new InputSnapshot(refs, h.SourceName, init, mask, h.Limit, h.RefLimit, h.Multiple, h.AutoTiling, h.TileSize);
                return new Generation(model, h.Parameters, inputs, h.Preview, h.Interval, h.Fit, Owner: h.Owner, Api: api, Upscale: h.Upscale, UpscaleOnly: h.UpscaleOnly) { Key = row.Id };
            });
            if (!Interrupted.Contains(row)) return;
            _saving[row.Id] = Task.CompletedTask;
            if (!Enqueue(generation, h.Retry, restoring: true))
            {
                _saving.Remove(row.Id);
                RecoveryMessage = L.Get("Img_QueueFull");
                return;
            }
            RemoveRow(row);
        }
        catch (Exception ex) { RecoveryMessage = L.F("Img_RecoveryFailed", ex.GetBaseException().Message); }
    }

    private void RemoveRow(PendingRow row)
    {
        Interrupted.Remove(row);
        _interruptedHeaders.Remove(row.Id);
        OnPropertyChanged(nameof(InterruptedTitle));
    }

    [RelayCommand]
    private async Task DeleteInterruptedAsync(PendingRow row)
    {
        if (_saving.ContainsKey(row.Id)) return;
        RemoveRow(row);
        try { await Task.Run(() => Recovery.Remove(row.Id)); }
        catch (Exception ex) { RecoveryMessage = ex.GetBaseException().Message; }
    }
}
