using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace OfflineChatter.Core.Engine;

/// <summary>Separate options in each launch profile. Unknown keys never become CLI switches.</summary>
public sealed class ModularSettings : Dictionary<string, string>
{
    public string Value(string key, string fallback = "") =>
        TryGetValue(key, out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : fallback;

    public ModularSettings Clone()
    {
        var copy = new ModularSettings();
        foreach (var pair in this) copy.Add(pair.Key, pair.Value);
        return copy;
    }
}

public sealed class ModularLaunch
{
    public List<string> Setup { get; } = new();
    public List<string> Serve { get; } = new();
    public int[] Devices { get; private set; } = Array.Empty<int>();
    public string[] Native { get; private set; } = Array.Empty<string>();
    public string? Config { get; private set; }
    public string? ModelFamily { get; private set; }
    public string? Quant { get; private set; }
    public string? LayerSplit { get; private set; }
    public string? Projection { get; private set; }
    public string? Placement { get; private set; }
    public string? Draft { get; private set; }
    public string? Vision { get; private set; }
    public string? Kv { get; private set; }
    public int? Context { get; private set; }
    public int? Parallel { get; private set; }
    public string? Model { get; private set; }
    public string? Mmproj { get; private set; }
    public string? Shape { get; private set; }
    public string? Family { get; private set; }
    public string? Backend { get; private set; }
    public string? Cache { get; private set; }
    public string? Alias { get; private set; }
    public string? Split { get; private set; }
    public string? DrafterPath { get; private set; }

    private static string Number(string field, string input, int min, int max)
    {
        if (!int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            throw new InvalidDataException($"{field} · {min}…{max}");
        return n.ToString(CultureInfo.InvariantCulture);
    }

    private static string Scalar(string field, string input)
    {
        if (!double.TryParse(input.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            || double.IsNaN(n) || double.IsInfinity(n)) throw new InvalidDataException(field);
        return n.ToString("R", CultureInfo.InvariantCulture);
    }

    public static ModularLaunch Create(EngineInstall engine, ServerLaunchOptions launch, string host, int port)
    {
        var o = launch.Modular ?? new ModularSettings();
        var tundra = engine.Manifest.Family == EngineFamily.Tundra;
        var mode = o.Value("Split", "auto");
        var placement = o.Value("Placement", "auto");
        var draft = o.Value("Draft", "auto");
        var folder = o.Value("Cache");
        if (folder != "" && (!Regex.IsMatch(folder, @"^[A-Za-z]:[\\/]") || folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0))
            throw new InvalidDataException("Cache · " + folder);
        if (!tundra && engine.Manifest.Shape is not ("qwen" or "ling32")) placement = "auto";
        if (mode is not ("auto" or "layers" or "ep" or "tp" or "replicas") || tundra && mode == "replicas")
            throw new InvalidDataException("GPU · " + mode);
        var layers = o.Value("LayerSplit");
        string[] List(string key, int min, int max) => o.Value(key).Split(',').Select(s => Number(key, s.Trim(), min, max)).ToArray();
        var devices = o.Value("Devices") == "" ? Array.Empty<string>() : List("Devices", 0, 63);
        if (devices.Distinct().Count() != devices.Length) throw new InvalidDataException("GPU · " + o.Value("Devices"));
        if (mode is "tp" or "ep" or "layers" or "replicas" && devices.Length == 0) devices = new[] { "0", "1" };
        if (mode is "tp" or "ep" && (!tundra || devices.Length is not (2 or 4))) throw new InvalidDataException("TP / EP · 2, 4 GPU");
        if (mode is "layers" or "replicas" && devices.Length < 2) throw new InvalidDataException("GPU · 2+");
        if (layers != "")
        {
            var cuts = List("LayerSplit", 1, 65535).Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            if (cuts.Length != devices.Length - 1 || !cuts.SequenceEqual(cuts.Distinct().OrderBy(x => x)) || mode is "tp" or "ep" or "replicas")
                throw new InvalidDataException("--layer-split · " + layers);
            layers = string.Join(",", cuts);
        }
        var plan = new ModularLaunch
        {
            Family = engine.Name, Shape = engine.Manifest.Shape, Split = mode, LayerSplit = layers,
            Model = launch.ModelPath, Mmproj = launch.MmprojPath, Alias = launch.Alias, Config = o.Value("Config"),
            ModelFamily = !tundra && engine.Manifest.Shape != "qwen" ? "auto" : o.Value("Family", "auto"), Quant = o.Value("Quant"), Cache = folder == "" ? launch.PreparationRoot : Path.Combine(folder, "OfflineChatter-inference"),
            Devices = devices.Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray(), Placement = placement,
            Draft = draft, DrafterPath = o.Value("DrafterPath"), Vision = o.Value("Vision", "auto"), Kv = o.Value("Kv"),
            Context = launch.ContextSize, Parallel = launch.Parallel, Projection = o.Value("Projection", "auto"),
            Native = ServerLaunchOptions.SplitCommandLine(o.Value("NativeArgs")).ToArray(),
            Backend = engine.Manifest.Backend switch { EngineBackend.Rocm => "hip", EngineBackend.Sycl => "sycl", _ => "cuda" }
        };
        var setup = plan.Setup;
        var serve = plan.Serve;
        void Flag(List<string> args, string name, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            if (value!.StartsWith("--", StringComparison.Ordinal) || value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                throw new InvalidDataException(name);
            args.Add("--" + name);
            args.Add(value);
        }
        void Int(List<string> args, string name, string key, int min = 0, int max = 1048576)
        {
            if (o.Value(key) != "") Flag(args, name, Number(name, o.Value(key), min, max));
        }
        Flag(serve, "host", host);
        Flag(serve, "port", port.ToString(CultureInfo.InvariantCulture));
        serve.Add("--offline");
        Int(serve, "max-queue", "MaxQueue");
        Int(serve, "queue-timeout", "QueueTimeout", 1, 600);
        Int(serve, "batch-groups", "BatchGroups", 1, 256);
        if (o.Value("Telemetry") == "true") serve.Add("--batch-telemetry");
        if (tundra)
        {
            if (mode is "tp" or "ep") Flag(serve, mode, devices.Length.ToString(CultureInfo.InvariantCulture));
            if (placement != "auto") Flag(serve, "offload", placement);
            if (draft != "auto") Flag(serve, "specdec", draft);
            if (launch.ContextSize > 0) Flag(serve, "max-context", launch.ContextSize.ToString());
            if (plan.Vision == "no") serve.Add("--no-vision");
            if (o.Value("NoCache") == "true") serve.Add("--no-prompt-cache");
            if (o.Value("NoTools") == "true") serve.Add("--no-tools");
            if (o.Value("NoThinking") == "true") serve.Add("--no-thinking");
            Flag(serve, "expert-predictor", o.Value("Predictor"));
            Flag(serve, "router-plugin", o.Value("Router"));
            Flag(serve, "looped-adapter", o.Value("Adapter"));
            if (o.Value("Cvec") != "" && plan.Projection != "off")
            {
                foreach (var file in o.Value("Cvec").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    Flag(serve, "cvec", file.Trim());
                    Flag(serve, "cvec-scale", Scalar("--cvec-scale", o.Value("Scale", "1")));
                    var range = o.Value("Layers");
                    if (range != "" && !Regex.IsMatch(range, @"\A\d+:(?:\d+|-1)\z")) throw new InvalidDataException("--cvec-layers");
                    Flag(serve, "cvec-layers", range);
                }
            }
        }
        else
        {
            setup.AddRange(new[] { "--setup", "--yes", "--no-start", "--no-browser" });
            Flag(setup, "backend", plan.Backend);
            if (plan.Backend == "cuda") Flag(setup, "cuda", engine.Manifest.BackendVersion);
            if (launch.ContextSize > 0) Flag(setup, "context", launch.ContextSize.ToString());
            if (launch.Parallel > 1) Flag(setup, "parallel", launch.Parallel.ToString());
            if (devices.Length == 1) Flag(setup, "gpu", devices[0]);
            if (devices.Length > 1)
            {
                if (mode == "layers") Flag(setup, "gpu-roles", string.Join(",", devices.Select((id,i) =>
                    id + (i == devices.Length - 1 ? "=main" : "=helper"))));
                else Flag(setup, "gpus", string.Join(",", devices));
                if (mode == "replicas") Flag(setup, "replicas", devices.Length.ToString(CultureInfo.InvariantCulture));
                Flag(setup, "layer-split", layers);
                if (o.Value("NoRemote") == "true") setup.Add("--no-remote-expert-opt");
            }
            if (plan.Shape == "ling32")
            {
                Flag(setup, "tier", placement switch { "ram" => "B", "nvme" => "C", "vram" => "A", _ => "auto" });
                if (o.Value("Turbo") == "true") setup.Add("--turbo-ssd");
                Int(setup, "cpu-coexec", "CpuWorkers");
                Flag(setup, "expert-skip", o.Value("ExpertSkip"));
                foreach (var pair in new[] { ("vram-budget-gib", "VramBudget"), ("ram-budget-gib", "RamBudget") })
                    if (o.Value(pair.Item2) != "") Flag(setup, pair.Item1, Scalar(pair.Item1, o.Value(pair.Item2)));
            }
            else if (plan.Shape == "qwen")
            {
                if (placement != "auto") Flag(setup, "low-ram", placement switch { "ram" => "resident", "nvme" => "mmap", _ => "off" });
                if (o.Value("RamBudget") != "") Flag(setup, "resident-budget-gib", Scalar("RAM", o.Value("RamBudget")));
            }
            Int(setup, "vram-reserve-mib", "Reserve");
            Int(setup, "peer-reserve-mib", "PeerReserve");
            if (draft != "auto") Flag(setup, "drafter", draft);
            if (plan.Vision != "auto") Flag(setup, "vision", plan.Vision);
            if (plan.Shape == "q4_lite") Flag(setup, "mtp-sidecar", plan.DrafterPath);
            if (draft == "off") Flag(setup, "mtp", "off");
            Int(setup, "vision-tokens", "VisionTokens", 1);
            Flag(setup, "kv", plan.Kv);
            Flag(setup, "kv-streaming", o.Value("Streaming"));
            Flag(setup, "draft-vocab", o.Value("Vocab"));
            if (plan.Shape == "q4_lite")
            {
                Flag(setup, "loop", o.Value("Loop"));
                Flag(setup, "ple", o.Value("Ple"));
            }
            if (plan.Shape is "q4_lite" or "ling32") Flag(setup, "thinking", o.Value("Thinking"));
            Flag(setup, "effort", o.Value("Effort"));
            if (plan.Shape == "qwen")
            {
                Flag(setup, "rope-scaling", o.Value("Rope"));
                if (o.Value("RopeScale") != "") Flag(setup, "rope-scale", Scalar("RoPE", o.Value("RopeScale")));
            }
            Flag(setup, "experimental-speed-projection", o.Value("SpeedProjection"));
        }
        return plan;
    }

    [JsonIgnore]
    public string Preview => (Setup.Count == 0 ? "" : "setup.py " + ServerLaunchOptions.JoinCommandLine(Setup) + Environment.NewLine)
        + Family + " serve --config " + (string.IsNullOrEmpty(Config) ? "<profile.json>" : ServerLaunchOptions.Quote(Config!))
        + " " + ServerLaunchOptions.JoinCommandLine(Serve)
        + (Devices.Length > 0 ? " · GPU " + string.Join(",", Devices) : "")
        + (Native.Length == 0 ? "" : Environment.NewLine + ServerLaunchOptions.JoinCommandLine(Native));

    internal static string? ErrorCode(string output)
    {
        var message = output.ToLowerInvariant();
        if (message.Contains("the published file is") || message.Contains("truncated") || message.Contains("sha-256")) return "Damaged";
        if (message.Contains("out of memory") || message.Contains("cudaerrormemoryallocation")) return "Memory";
        if (message.Contains("not enough free disk") || message.Contains("no space left")) return "Disk";
        if (message.Contains("filenotfounderror") || message.Contains("expected one") || message.Contains(" is missing")) return "Missing";
        if (message.Contains("no expert tensors") || message.Contains("select a supported model family")
            || message.Contains("choose quantization") || message.Contains("unsupported architecture")) return "Family";
        return null;
    }

    public static string HostArguments()
    {
        using var stream = typeof(ModularLaunch).Assembly.GetManifestResourceStream("ModularHost.py")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return ServerLaunchOptions.JoinCommandLine(new[] { "-I", "-B", "-u", "-X", "utf8", "-c", reader.ReadToEnd() });
    }

    public void Configure(ProcessStartInfo psi, string apiKey)
    {
        if (apiKey.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0 || string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains(",") || apiKey.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("API key");
        foreach (var key in psi.EnvironmentVariables.Keys.Cast<string>().ToArray())
            if (key.StartsWith("STRATA_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("TUNDRA_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) || key == "ENGINE")
                psi.EnvironmentVariables.Remove(key);
        psi.EnvironmentVariables["OC_PLAN"] = JsonConvert.SerializeObject(this);
        psi.EnvironmentVariables["STRATA_API_KEY"] = apiKey;
        psi.EnvironmentVariables["PYTHONUTF8"] = "1";
        psi.EnvironmentVariables["PYTHONNOUSERSITE"] = "1";
        psi.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
    }
}
