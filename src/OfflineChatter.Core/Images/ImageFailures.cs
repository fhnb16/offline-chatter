using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace OfflineChatter.Core.Images;

/// <summary>Причина неудачного задания по выводу sd-server.</summary>
public enum ImageFailureKind
{
    Unknown,
    /// <summary>Менеджер памяти sd.cpp не нашёл места в ОЗУ («RAM weight/graph capacity exceeded») — в подкачку он не уходит.</summary>
    RamExhausted,
    /// <summary>Не хватило видеопамяти.</summary>
    VramExhausted,
    /// <summary>Qwen3-VL не смог выделить рабочую память CUDA для кодирования промпта.</summary>
    TextEncoderVramExhausted,
    /// <summary>Диффузионная модель вернула пустой результат; часто это следствие нехватки памяти при большом размере.</summary>
    DiffusionOutputFailed,
}

/// <summary>
/// Объяснение ошибки задания. Сервер возвращает лишь «prompt encoding failed» / «VAE encode failed»,
/// а причина видна только в его выводе: «[E] RAM weight capacity exceeded. Requested … bytes, … available».
/// </summary>
public static class ImageFailures
{
    private static readonly Regex Capacity = new(@"(?<dev>\S+)\s+(?:weight|graph|compute|cache|workspace)?\s*capacity exceeded",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex DeviceOom = new(@"out of memory|cudaMalloc failed|ErrorOutOfDeviceMemory|failed to allocate .*(CUDA|Vulkan|VRAM)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex DeviceCapacity = new(@"cannot make enough memory available on (?<dev>\S+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex Qwen3VlCapacityFailure = new(@"qwen3vl segment .* failed during allocated capacity check",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex HostOom = new(@"failed to allocate .*(CPU|host)|std::bad_alloc",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex EmptyDiffusionOutput = new(@"diffusion output shape \[\]\s+does not match input",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static ImageFailureKind Classify(IEnumerable<string> lines, string? errorMessage = null)
    {
        var qwen3VlCapacityFailure = false;
        foreach (var line in lines)
        {
            if (Qwen3VlCapacityFailure.IsMatch(line)) qwen3VlCapacityFailure = true;
            var failure = ClassifyLine(line);
            if (failure == ImageFailureKind.VramExhausted && qwen3VlCapacityFailure)
                return ImageFailureKind.TextEncoderVramExhausted;
            if (failure != ImageFailureKind.Unknown) return failure;
        }
        return errorMessage == null ? ImageFailureKind.Unknown : ClassifyLine(errorMessage);
    }

    private static ImageFailureKind ClassifyLine(string line)
    {
        var m = Capacity.Match(line);
        if (m.Success)
        {
            var dev = m.Groups["dev"].Value.TrimEnd(':');
            return string.Equals(dev, "RAM", System.StringComparison.OrdinalIgnoreCase) || dev.StartsWith("CPU", System.StringComparison.OrdinalIgnoreCase)
                ? ImageFailureKind.RamExhausted
                : ImageFailureKind.VramExhausted;
        }
        m = DeviceCapacity.Match(line);
        if (m.Success)
        {
            var dev = m.Groups["dev"].Value.TrimEnd(':');
            return string.Equals(dev, "RAM", System.StringComparison.OrdinalIgnoreCase) || dev.StartsWith("CPU", System.StringComparison.OrdinalIgnoreCase)
                ? ImageFailureKind.RamExhausted
                : ImageFailureKind.VramExhausted;
        }
        if (HostOom.IsMatch(line)) return ImageFailureKind.RamExhausted;
        if (DeviceOom.IsMatch(line)) return ImageFailureKind.VramExhausted;
        if (EmptyDiffusionOutput.IsMatch(line)) return ImageFailureKind.DiffusionOutputFailed;
        return ImageFailureKind.Unknown;
    }
}
