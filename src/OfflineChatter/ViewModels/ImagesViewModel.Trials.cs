using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Images;
using OfflineChatter.Localization;

namespace OfflineChatter.ViewModels;

public sealed partial class ImagesViewModel
{
    public ObservableCollection<string> TrialResults { get; } = new();

    private static string TrialName(ImageTrial t) =>
        $"{(t.Cpu ? "CPU" : "GPU")} · {t.Side}" + (t.Reference > 0 ? $" / {t.Reference}" : "") +
        (t.Prefix == false ? " · " + L.Get("Img_NoPrefix") : "");

    [RelayCommand]
    private async Task CompareMemoryAsync()
    {
        if (!CanGenerate() || SelectedModel == null || !CanFinal2K || _activeEngine is not { } engine)
        { Error = L.Get("Img_NoModel"); return; }
        if (string.IsNullOrWhiteSpace(Prompt)) { Error = L.Get("Img_EmptyPrompt"); return; }
        if (CheckPromptTags() is { } problem) { Error = problem; return; }
        var model = SelectedModel.Model;
        var original = CurrentParams();
        if (original.Seed < 0) original.Seed = _seeds.Next();
        var input = SnapshotInputs(original);
        var flags = await Task.Run(() => _s.GetImageFlagsAsync(engine));
        var group = Guid.NewGuid();
        foreach (var t in ImageTrial.Plan(flags, input.Refs.Count > 0))
        {
            var p = original.Clone();
            p.BatchCount = 1;
            p.LongSide = t.Side;
            p.SizeFromRef = false;
            p.SizeScale = 2;
            (p.Width, p.Height) = ImageInputPolicy.SizeForLongSide(p.Width, p.Height, t.Side, model.Preset.RoundTo);
            var snapshot = input with { RefLimit = t.Reference, LimitSize = true };
            if (Enqueue(new(model, p, snapshot, "none", 1, false, Benchmark: t, TrialGroup: group), false)) continue;
            Error = L.Get("Img_QueueFull");
            break;
        }
    }

    private async Task<AttemptResult> RunTrialAsync(Generation job, CancellationTokenSource cts)
    {
        using var sampleToken = new CancellationTokenSource();
        var sample = new ImageMemorySample();
        var stopped = false;
        int prefixRetries = 0;
        void Observe(object? sender, string line)
        {
            if (line.Contains("insufficient memory for prefix caching")) Interlocked.Increment(ref prefixRetries);
        }
        _s.ImageServer.OutputLine += Observe;
        var monitor = Task.Run(() => sample.MeasureAsync(_s.ImageServer, sampleToken.Token, () =>
        {
            stopped = true;
            cts.Cancel();
        }));
        AttemptResult? outcome = null;
        try
        {
            outcome = await RunGenerationAsync(job, cts);
            return outcome;
        }
        finally
        {
            _s.ImageServer.OutputLine -= Observe;
            sampleToken.Cancel();
            await monitor;
            if (stopped)
            {
                foreach (var pending in _queue.Jobs.Where(j => j.Input.TrialGroup == job.TrialGroup && j != _queue.Active && !j.Finished).ToArray())
                    CancelJob(pending.Id);
                Error = L.Get("Img_TrialStopped");
            }
            var ok = outcome is { Error: null, Cancelled: false };
            var text = L.F("Img_TrialResult", TrialName(job.Benchmark!), (sample.DurationMs / 1000d).ToString("0.0", CultureInfo.CurrentCulture),
                sample.PeakPrivateMb, sample.PeakGpuUsedMb, sample.MinFreeRamMb, sample.MinFreeCommitMb, sample.CommitLimitMb,
                outcome?.SecondsPerStep?.ToString("0.00", CultureInfo.CurrentCulture) ?? "—", prefixRetries);
            TrialResults.Insert(0, text + " · " + L.Get(ok ? "Enum_ImageJobState_Completed" : outcome?.Cancelled == true ? "Img_Canceled" : "Enum_ImageJobState_Failed"));
            while (TrialResults.Count > 20) TrialResults.RemoveAt(TrialResults.Count - 1);
            Log.Info("Images", "Memory trial", new { job.Benchmark, sample, ok, prefixRetries, secondsPerStep = outcome?.SecondsPerStep });
        }
    }
}
