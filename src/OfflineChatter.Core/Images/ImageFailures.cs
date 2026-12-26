using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace OfflineChatter.Core.Images;

/// <summary>Причина неудачного задания по выводу sd-server.</summary>
public enum ImageFailureKind
{
    Unknown,
    /// <summary>Менеджер памяти sd.cpp не нашёл места в ОЗУ («RAM weight/graph capacity exceeded») — в подкачку он не уходит.</summary>
    RamExhausted,
    /// <summary>Не хватило видеопамяти (непонятно, какому модулю).</summary>
    VramExhausted,
    /// <summary>Qwen3-VL не смог выделить рабочую память CUDA для кодирования промпта.</summary>
    TextEncoderVramExhausted,
    /// <summary>Диффузионная модель вернула пустой результат; часто это следствие нехватки памяти при большом размере.</summary>
    DiffusionOutputFailed,
    /// <summary>
    /// Блоку диффузионной модели не хватило видеопамяти. Блок не делится, выгрузка весов не помогает — помогает только
    /// меньший размер выхода или референсов.
    /// </summary>
    DiffusionVramExhausted,
}

/// <summary>Разбор ошибки: причина и, если сервер их назвал, сколько памяти просил блок и сколько было свободно.</summary>
public sealed record ImageFailureReport(ImageFailureKind Kind, double? NeedMb = null, double? AvailableMb = null)
{
    // A request for additional CUDA storage while the graph already occupies VRAM is not a measurement of the whole graph.
    public bool PartialAllocation { get; init; }

    public static ImageFailureReport None { get; } = new(ImageFailureKind.Unknown);
}

/// <summary>
/// Объяснение ошибки задания. Сервер возвращает лишь «prompt encoding failed» / «diffusion output shape [] …»,
/// а причина видна только в его выводе: «[E] RAM weight capacity exceeded…», «[E] qwen_image_2_1 segment 2/34 … failed»,
/// «[W] … cannot make enough memory available on CUDA0: need 7550 MB device …».
/// </summary>
public static class ImageFailures
{
    private static readonly Regex Capacity = new(@"(?<dev>\S+)\s+(?:weight|graph|compute|cache|workspace)?\s*capacity exceeded",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex DeviceOom = new(@"out of memory|cudaMalloc failed|ErrorOutOfDeviceMemory|failed to allocate .*(CUDA|Vulkan|VRAM)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex DeviceCapacity = new(@"cannot make enough memory available on (?<dev>[^\s:]+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NeedAvailable = new(@"need (?<need>[\d.]+) MB device\b(?:\s*/\s*(?<budget>[\d.]+) MB budget)?.*?available (?<avail>[\d.]+) MB device",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>«[E] qwen_image_2_1 segment 2/34 (qwen_image_2_1.transformer_blocks.0) failed during weight preparation».</summary>
    private static readonly Regex SegmentFailure = new(@"\b(?<module>[A-Za-z][\w.]*)\s+segment\s+\d+/\d+\s+\([^)]*\)\s+failed",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex HostOom = new(@"failed to allocate .*(CPU|host)|std::bad_alloc",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex EmptyDiffusionOutput = new(@"diffusion output shape \[\]\s+does not match input",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex PromptEncodingFailed = new(@"prompt encoding failed",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private enum Stage { Unknown, TextEncoder, Diffusion, Vae }

    public static ImageFailureKind Classify(IEnumerable<string> lines, string? errorMessage = null) => Analyze(lines, errorMessage).Kind;

    public static ImageFailureReport Analyze(IEnumerable<string> lines, string? errorMessage = null)
    {
        // sd-server retries inside a single request. A recovered CUDA failure can precede a fatal RAM error.
        var list = new List<string>();
        foreach (var line in lines)
        {
            if (line.IndexOf("retrying without it for this sampling run", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("retrying with spatial tiling", System.StringComparison.OrdinalIgnoreCase) >= 0)
                list.Clear();
            else list.Add(line);
        }
        // Какой модуль упал: по ответу сервера, иначе по последней строке «segment … failed». Строки «[W] … need … MB» и
        // «[E] segment … failed» приходят в любом порядке, а удачные задания тоже содержат провалы с повтором без кэша префикса.
        var stage = errorMessage != null && EmptyDiffusionOutput.IsMatch(errorMessage) ? Stage.Diffusion
            : errorMessage != null && PromptEncodingFailed.IsMatch(errorMessage) ? Stage.TextEncoder
            : Stage.Unknown;
        if (stage == Stage.Unknown)
        {
            foreach (var line in list)
            {
                var m = SegmentFailure.Match(line);
                if (m.Success) stage = StageOf(m.Groups["module"].Value);
                else if (PromptEncodingFailed.IsMatch(line)) stage = Stage.TextEncoder;
            }
        }

        var kind = ImageFailureKind.Unknown;
        Match? allocation = null;
        foreach (var line in list)
        {
            var reason = ClassifyLine(line);
            if (reason is not (ImageFailureKind.RamExhausted or ImageFailureKind.VramExhausted)) continue;
            kind = reason;
            var match = NeedAvailable.Match(line);
            allocation = match.Success ? match : null;
        }
        if (kind == ImageFailureKind.Unknown)
        {
            if (errorMessage != null) kind = ClassifyLine(errorMessage);
            if (kind == ImageFailureKind.Unknown && list.Any(l => EmptyDiffusionOutput.IsMatch(l)))
                kind = ImageFailureKind.DiffusionOutputFailed;
        }
        if (kind == ImageFailureKind.VramExhausted)
        {
            kind = stage switch
            {
                Stage.TextEncoder => ImageFailureKind.TextEncoderVramExhausted,
                Stage.Diffusion => ImageFailureKind.DiffusionVramExhausted,
                _ => ImageFailureKind.VramExhausted,
            };
        }
        if (allocation == null) return new ImageFailureReport(kind);
        var need = Number(allocation.Groups["need"].Value);
        var available = Number(allocation.Groups["avail"].Value);
        var budget = allocation.Groups["budget"];
        return new ImageFailureReport(kind, need, available)
        {
            PartialAllocation = budget.Success && Number(budget.Value) > need,
        };
    }

    private static Stage StageOf(string module)
    {
        var m = module.ToLowerInvariant();
        if (m.Contains("vae") || m.StartsWith("tae", System.StringComparison.Ordinal)) return Stage.Vae;
        if (m.Contains("qwen3vl") || m.Contains("qwen2vl") || m.Contains("vl") && m.Contains("qwen") || m.StartsWith("llm", System.StringComparison.Ordinal)
            || m.Contains("clip") || m.Contains("t5") || m.Contains("mistral") || m.Contains("gemma")) return Stage.TextEncoder;
        return Stage.Diffusion;
    }

    private static double Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static ImageFailureKind ClassifyLine(string line)
    {
        var m = Capacity.Match(line);
        if (m.Success) return DeviceKind(m.Groups["dev"].Value);
        m = DeviceCapacity.Match(line);
        if (m.Success) return DeviceKind(m.Groups["dev"].Value);
        if (HostOom.IsMatch(line)) return ImageFailureKind.RamExhausted;
        if (DeviceOom.IsMatch(line)) return ImageFailureKind.VramExhausted;
        if (EmptyDiffusionOutput.IsMatch(line)) return ImageFailureKind.DiffusionOutputFailed;
        return ImageFailureKind.Unknown;
    }

    private static ImageFailureKind DeviceKind(string device)
    {
        var dev = device.TrimEnd(':');
        return string.Equals(dev, "RAM", System.StringComparison.OrdinalIgnoreCase) || dev.StartsWith("CPU", System.StringComparison.OrdinalIgnoreCase)
            ? ImageFailureKind.RamExhausted
            : ImageFailureKind.VramExhausted;
    }
}
