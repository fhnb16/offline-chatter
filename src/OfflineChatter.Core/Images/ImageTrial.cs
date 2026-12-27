using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Engine;

namespace OfflineChatter.Core.Images;

public sealed record ImageTrial(int Side, int Reference, bool Cpu, bool? Prefix)
{
    public const string PrefixOption = "qwen_image_2_1_prefix_cache";

    public static IReadOnlyList<ImageTrial> Plan(FlagCatalog? flags, bool references)
    {
        var prefix = flags?.Find("--model-args")?.Description.IndexOf(PrefixOption, StringComparison.Ordinal) >= 0;
        var trials = new List<ImageTrial>();
        var limit = references ? 1536 : 0;
        bool? use = prefix ? true : null;
        trials.Add(new(1536, limit, false, use));
        trials.Add(new(1760, limit, false, use));
        if (references) trials.Add(new(1760, 1024, false, use));
        if (prefix) trials.Add(new(1536, limit, false, false));
        if (flags?.Supports("--clip-on-cpu") == true) trials.Add(new(1536, limit, true, use));
        return trials;
    }

    public void Apply(ImageServerOptions options)
    {
        options.ClipOnCpu = Cpu;
        if (Prefix == null) return;
        var args = (options.ModelArgs ?? "").Split(',').Where(a => a.Length != 0 &&
            !a.TrimStart().StartsWith(PrefixOption + "=", StringComparison.Ordinal));
        options.ModelArgs = string.Join(",", args.Concat(new[] { PrefixOption + "=" + (Prefix.Value ? "true" : "false") }));
    }
}

public sealed class ImageMemorySample
{
    public long MinFreeRamMb { get; private set; } = long.MaxValue;
    public long PeakPrivateMb { get; private set; }
    public long PeakGpuUsedMb { get; private set; }
    public long MinFreeCommitMb { get; private set; } = long.MaxValue;
    public long CommitLimitMb { get; private set; }
    public long DurationMs { get; private set; }

    public async Task MeasureAsync(ImageServer server, CancellationToken ct, Action? onLowMemory = null)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            do
            {
                MinFreeRamMb = Math.Min(MinFreeRamMb, HardwareProbe.Memory().available >> 20);
                if (MinFreeRamMb < 1536 && onLowMemory != null)
                {
                    onLowMemory();
                    onLowMemory = null;
                }
                var (limit, available) = HardwareProbe.CommitMemory();
                CommitLimitMb = limit >> 20;
                MinFreeCommitMb = Math.Min(MinFreeCommitMb, available >> 20);
                PeakPrivateMb = Math.Max(PeakPrivateMb, (server.PrivateMemoryBytes() ?? 0) >> 20);
                PeakGpuUsedMb = Math.Max(PeakGpuUsedMb, (GpuMemory.QueryNvidia()?.Used ?? 0) >> 20);
                await Task.Delay(250, ct).ConfigureAwait(false);
            } while (!ct.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { DurationMs = sw.ElapsedMilliseconds; }
    }
}
