using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using OfflineChatter.Core.Diagnostics;
using OfflineChatter.Core.Engine;
using OfflineChatter.Core.Images;
using OfflineChatter.Core.Storage;

internal static class Program
{
    private static bool OtherServer(int? own) => Process.GetProcessesByName("sd-server").Any(p => p.Id != own);

    private static byte[] Reference(int side)
    {
        using var bitmap = new Bitmap(side, side * 3 / 4);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.WhiteSmoke);
        g.ScaleTransform(side / 1024f, side / 1024f);
        g.FillRectangle(Brushes.MidnightBlue, 100, 160, 300, 410);
        g.FillEllipse(Brushes.DarkOrange, 450, 180, 400, 400);
        using var data = new MemoryStream();
        bitmap.Save(data, ImageFormat.Png);
        return data.ToArray();
    }

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var skip = 0;
            if (args.LastOrDefault()?.StartsWith("--skip=") == true)
            {
                skip = int.Parse(args.Last().Substring(7));
                args = args.Take(args.Length - 1).ToArray();
            }
            if (args.Length != 2 && !(args.Length == 3 && args[2] is "--disk" or "--compact")) throw new ArgumentException("ImageTrials <OfflineChatter data> <new report directory> [--disk|--compact] [--skip=N]");
            var source = new AppPaths(args[0], true);
            var dest = new AppPaths(args[1], true);
            if (Directory.Exists(dest.Root)) throw new IOException("Use a new report directory");
            var settings = JsonFile.Read<AppSettings>(source.SettingsFile)!.Images;
            var model = JsonFile.Read<ImageModel[]>(source.ImageModelsFile)!.Single(m => m.Id == settings.ActiveModelId);
            if (!model.IsReady || model.Preset.Family is not (ImageFamily.QwenImage21 or ImageFamily.QwenImage21Turbo))
                throw new InvalidOperationException("Select an installed Qwen-Image 2.1 model");
            var engine = new SdEngineRegistry(source.ImageEngine, settings).Active!;
            if (engine.IsExternal || !Path.GetFullPath(engine.Directory).StartsWith(source.ImageEngine + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Installed engine required");
            var flags = SdHelp.Parse(File.ReadAllText(Path.Combine(engine.Directory, "help.txt")));
            var launch = settings.Launch.Clone();
            launch.ExtraArgs = null;
            launch.ModelArgs = null;
            var compact = args.Length == 3 && args[2] == "--compact";
            if (args.Length == 3)
            {
                if (flags?.Supports("--params-backend") != true) throw new InvalidOperationException("No disk backend");
                launch.ParamsBackend = compact ? "disk" : "te=disk,diffusion=disk";
                launch.Mmap = true;
            }
            using var local = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
            var trials = ImageTrial.Plan(flags, true);
            Console.WriteLine(JsonConvert.SerializeObject(trials));
            Directory.CreateDirectory(dest.Root);
            foreach (var t in trials.Skip(skip))
            {
                for (int wait = 0; ; wait++)
                {
                    if (OtherServer(null)) throw new InvalidOperationException("Another image server is running");
                    if (HardwareProbe.Memory().available >= 11L << 30 && !(GpuMemory.QueryNvidia()?.Free < 5L << 30)) break;
                    if (wait >= 30) throw new InvalidOperationException("Free RAM or VRAM is low");
                    await Task.Delay(1000);
                }
                using var server = new ImageServer(dest.Root);
                var options = ImageServerOptions.Resolve(model, launch);
                ImageMemoryPolicy.Configure(options, launch, flags, false, HardwareProbe.Memory().total, false);
                t.Apply(options);
                var p = new ImageGenParams();
                p.ApplyPreset(model.Preset);
                p.Family = model.Family;
                p.Mode = ImageMode.Edit;
                if (compact)
                {
                    p.Steps = 2;
                    p.Sigmas = "1,0.89508,0";
                }
                p.Seed = 271828;
                p.Prompt = "Change the orange circle to a green circle. Keep the blue rectangle and the background.";
                (p.Width,p.Height) = ImageInputPolicy.SizeForLongSide(4,3,t.Side,model.Preset.RoundTo);
                var request = new ImageRequest { Params = p, VaeTiling = true, VaeTileSize = compact ? 256 : 512, RefImages = new[] { Reference(t.Reference) } };
                var sample = new ImageMemorySample();
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
                using var monitoring = new CancellationTokenSource();
                using var guard = new Timer(_ =>
                {
                    if (OtherServer(server.Pid) || HardwareProbe.Memory().available < 1536L << 20)
                    {
                        try { limit.Cancel(); }
                        catch (ObjectDisposedException) { }
                    }
                }, null, 1500, 250);
                var task = sample.MeasureAsync(server, monitoring.Token);
                ImageResult? result = null;
                string? failure = null;
                int fallback = 0;
                server.OutputLine += (_, line) => { if (line.Contains("insufficient memory for prefix caching")) Interlocked.Increment(ref fallback); };
                try
                {
                    await server.StartAsync(engine, model, options, flags, limit.Token);
                    if (server.State != ServerState.Ready) throw new InvalidOperationException("Startup failed");
                    result = await new ImageClient(local, server.BaseUrl).GenerateAsync(request, limit.Token);
                }
                catch (Exception ex)
                {
                    failure = ex.GetType().Name + "/" + ImageFailures.Classify(server.TailSince(0), ex.Message);
                }
                finally
                {
                    guard.Change(Timeout.Infinite, Timeout.Infinite);
                    monitoring.Cancel();
                    await task;
                    await server.StopAsync();
                }
                var item = new { trial = t, launch.ParamsBackend, p.Steps, request.VaeTileSize, sample, elapsedSeconds = result?.Elapsed.TotalSeconds, result?.SecondsPerStep, fallback, failure };
                Console.WriteLine(JsonConvert.SerializeObject(item));
                File.AppendAllText(Path.Combine(dest.Root,"trials.jsonl"), JsonConvert.SerializeObject(item) + Environment.NewLine);
                if (limit.IsCancellationRequested || failure == "InvalidOperationException/Unknown") return 2;
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
